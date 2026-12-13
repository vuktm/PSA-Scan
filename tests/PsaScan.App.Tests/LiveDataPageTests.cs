using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsaScan.App.Views;
using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;
using PsaScan.Presentation;
using PsaScan.Presentation.LiveData;
using static PsaScan.App.Tests.PageTestHelpers;

namespace PsaScan.App.Tests;

public sealed class LiveDataPageTests : IDisposable
{
    private const string Edc = "EDC17C10_BR2";
    private const string LivePage = "Live data";
    private const string UnverifiedTip = "From the public PSA-RE list, not yet checked on your car";

    /// <summary>Each test gets its own settings and recordings: "checked" marks must not leak between tests.</summary>
    private readonly string _user = Path.Combine(Path.GetTempPath(), "psascan-live-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_user)) Directory.Delete(_user, recursive: true); }
        catch (IOException) { /* a recording still open on a slow CI box: the temp folder is cleaned later */ }
    }

    /// <summary>Like the real app: the view-model's work comes back to the UI thread through the dispatcher.</summary>
    private ShellViewModel Shell(Func<Task<string?>>? pick = null, Func<string, Task<string?>>? ask = null,
        Func<ConnectionSettings, IDiagnosticChannel>? channels = null) =>
        CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(false),
            a => Dispatcher.UIThread.Post(a), () => Array.Empty<string>(), channels, userFolder: _user,
            pickRecording: pick, askRecordingName: ask);

    private static async Task Until(Func<bool> condition, string because, int ms = 10000)
    {
        for (var waited = 0; waited < ms && !condition(); waited += 20)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        condition().Should().BeTrue(because);
    }

    private static Button ButtonWithText(Control root, string text) =>
        root.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == text);

    private static List<Control> TableRows(Window window) =>
        window.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "ReadingRow").Cast<Control>().ToList();

    private static void Click(Window window, Control control) => FaultsPageTests.Click(window, control);

    private string WriteRecording()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(_user);
        var path = Path.Combine(_user, "drive.psalive");
        var header = new RecordingHeader("1.0", null, "ELM327", t0, new List<RecordedReading>
        {
            new("obd.010C", "Engine speed", "rpm", "obd", true, false),
            new("obd.0105", "Coolant temperature", "°C", "obd", true, false),
        });
        var w = LiveRecordingWriter.Create(path, header);
        for (var s = 0; s < 30; s++)
        {
            var t = t0.AddSeconds(s);
            w.Add(new[]
            {
                new LiveSample(t, "obd.010C", null, new DecodedValue("obd.010C", ValueStatus.Ok, 800 + s * 50, null, "rpm")),
                new LiveSample(t, "obd.0105", null, new DecodedValue("obd.0105", ValueStatus.Ok, 60 + s, null, "°C")),
            });
            if (s == 10) w.AddMarker(new Marker(t, "hill"));
        }
        w.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    private string WriteAfterRecording()
    {
        var t0 = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(_user);
        var path = Path.Combine(_user, "after.psalive");
        var header = new RecordingHeader("1.0", null, "ELM327", t0, new List<RecordedReading>
        {
            new("obd.010C", "Engine speed", "rpm", "obd", true, false),
            new("obd.010D", "Vehicle speed", "km/h", "obd", true, false),
        });
        var w = LiveRecordingWriter.Create(path, header);
        for (var s = 0; s < 20; s++)
        {
            var t = t0.AddSeconds(s);
            w.Add(new[]
            {
                new LiveSample(t, "obd.010C", null, new DecodedValue("obd.010C", ValueStatus.Ok, 900 + s * 40, null, "rpm")),
                new LiveSample(t, "obd.010D", null, new DecodedValue("obd.010D", ValueStatus.Ok, s * 3, null, "km/h")),
            });
            if (s == 4) w.AddMarker(new Marker(t, "hill"));
        }
        w.SetName("After the new injector");
        w.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    [AvaloniaFact]
    public async Task Comparison_draws_b_dashed_adds_columns_and_closes()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var picks = new Queue<string>(new[] { WriteRecording(), WriteAfterRecording() });
            var shell = Shell(pick: () => Task.FromResult<string?>(picks.Dequeue()));
            var window = ShowWindow(shell, LivePage);
            var live = shell.LiveData;
            var graph = Find<LiveGraph>(window, "Graph");
            var columns = Find<Control>(window, "ComparisonHeader");
            var compare = Find<Button>(window, "CompareButton");
            columns.IsEffectivelyVisible.Should().BeFalse();
            compare.IsEffectivelyVisible.Should().BeFalse("only in replay");

            Click(window, Find<Button>(window, "ReplayButton"));
            await Until(() => live.Replay is not null, "the recording opens");
            live.ToggleGraphCommand.Execute(live.Rows[0]); // engine speed: in both
            live.ToggleGraphCommand.Execute(live.Rows[1]); // coolant: only in A
            Dispatcher.UIThread.RunJobs();
            compare.IsEffectivelyVisible.Should().BeTrue();
            Find<Control>(window, "ComparisonPanel").IsEffectivelyVisible.Should().BeFalse();

            Click(window, compare);
            await Until(() => live.IsComparing, "B opens");
            Dispatcher.UIThread.RunJobs();

            Find<Control>(window, "ComparisonPanel").IsEffectivelyVisible.Should().BeTrue();
            Find<TextBlock>(window, "ComparisonTitle").Text.Should().Be("A: drive.psalive  vs  B: After the new injector");
            columns.IsEffectivelyVisible.Should().BeTrue();
            columns.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Should()
                .Equal("A min", "A max", "A avg", "B min", "B max", "B avg", "B−A");
            TableRows(window).Should().HaveCount(3, "vehicle speed is only in B and gets its own row");
            var cells = window.GetVisualDescendants().OfType<Control>().Where(c => c.Name == "ComparisonCells").ToList();
            cells.Should().HaveCount(3).And.OnlyContain(c => c.IsEffectivelyVisible);
            // The name column is narrow with the comparison columns: names wrap at spaces only, never mid-word.
            window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "ReadingName").Should().HaveCount(3)
                .And.OnlyContain(t => t.TextWrapping == TextWrapping.WrapWithOverflow && t.IsEffectivelyVisible);
            var rpmTexts = cells[0].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            rpmTexts.Should().Equal("800", "2250", "1525", "900", "1660", "1280", "-245");
            cells[1].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Skip(3).Should()
                .OnlyContain(t => t == ComparisonRow.Missing, "coolant is not in B");

            graph.DrawnSeries.Should().Equal("obd.010C", "obd.0105");
            graph.DrawnComparisonSeries.Should().Equal(new[] { "obd.010C" }, "coolant is only in A");
            var lines = graph.Plot.GetPlottables().OfType<ScottPlot.Plottables.Scatter>().ToList();
            lines.Should().HaveCount(3);
            var dashed = lines.Where(l => l.LinePattern.Equals(ScottPlot.LinePattern.Dashed)).ToList();
            dashed.Should().ContainSingle();
            dashed[0].Color.Should().Be(lines[0].Color, "same colour as A's line");
            graph.Plot.Axes.Bottom.Range.Max.Should().BeApproximately(29, 0.01, "A is the longer one");

            var cmp = live.Replay!.Comparison!;
            Find<RadioButton>(window, "AlignAtMarker").IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            cmp.Alignment.Should().Be(ComparisonAlignment.AtMarker);
            cmp.OffsetB.Should().Be(TimeSpan.FromSeconds(6), "A's marker at 10 s, B's at 4 s");
            graph.Plot.GetPlottables().OfType<ScottPlot.Plottables.Scatter>()
                .Single(l => l.LinePattern.Equals(ScottPlot.LinePattern.Dashed)).Data.GetScatterPoints()[0].X
                .Should().BeApproximately(6, 0.01);

            Click(window, Find<Button>(window, "CloseComparisonButton"));
            Dispatcher.UIThread.RunJobs();
            live.IsComparing.Should().BeFalse();
            live.Replay.Should().NotBeNull();
            columns.IsEffectivelyVisible.Should().BeFalse();
            TableRows(window).Should().HaveCount(2);
            graph.DrawnComparisonSeries.Should().BeEmpty();
            graph.Plot.GetPlottables().OfType<ScottPlot.Plottables.Scatter>().Should().HaveCount(2);
            window.Close();
        }
        finally { Logger.Sink = previous; }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Page_binds_without_errors()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var path = WriteRecording();
            var shell = Shell(pick: () => Task.FromResult<string?>(path));
            var window = ShowWindow(shell, LivePage);
            Find<Panel>(window, "LiveDataPage").IsEffectivelyVisible.Should().BeTrue();
            await ConnectSimulatorAsync(shell);
            var live = shell.LiveData;

            await live.ApplyPresetCommand.ExecuteAsync("Basics");
            live.ToggleGraphCommand.Execute(live.Rows[0]);
            await live.StartCommand.ExecuteAsync(null);
            await Until(() => live.Rows[0].Status == ValueStatus.Ok, "the demo answers");
            await live.ToggleRecordCommand.ExecuteAsync(null);
            await Until(() => live.IsRecording, "recording");
            await live.StopCommand.ExecuteAsync(null);
            await Until(() => !live.IsRunning && !live.IsEndingRecording, "stopped");

            await live.OpenReplayCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            live.Replay!.Position = 0.5;
            Dispatcher.UIThread.RunJobs();
            live.CloseReplayCommand.Execute(null);

            Go(window, shell, "Vehicle");
            Go(window, shell, LivePage);
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Preset_button_fills_table()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        var presets = Find<ItemsControl>(window, "PresetButtons");
        presets.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).Should().Equal("Basics", "DPF", "Injectors");
        Find<TextBlock>(window, "EmptyHint").IsEffectivelyVisible.Should().BeTrue();

        Click(window, ButtonWithText(presets, "Basics"));

        shell.LiveData.Rows.Should().HaveCount(7);
        TableRows(window).Should().HaveCount(7);
        var text = string.Join(" | ", window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        text.Should().Contain("Engine speed").And.Contain("rpm");
        Find<TextBlock>(window, "EmptyHint").IsEffectivelyVisible.Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public async Task Unverified_marker_visible()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        var live = shell.LiveData;
        live.ChooseModelCommand.Execute(Edc);
        await live.ApplyPresetCommand.ExecuteAsync("DPF");
        Dispatcher.UIThread.RunJobs();

        live.Rows.Should().NotBeEmpty().And.OnlyContain(r => r.IsUnverified);
        var marks = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "UnverifiedMark").ToList();
        marks.Should().HaveCount(live.Rows.Count).And.OnlyContain(m => m.IsEffectivelyVisible);
        marks.Should().OnlyContain(m => ToolTip.GetTip(m) as string == UnverifiedTip);

        // Right-click menu: "Mark as checked on my car" removes the ⚠ (stored per user), "Remove" drops the row.
        var row = TableRows(window)[0];
        var menu = row.ContextMenu!;
        menu.Open(row);
        Dispatcher.UIThread.RunJobs();
        menu.Items.OfType<MenuItem>().Where(m => m.IsVisible).Select(m => m.Header as string)
            .Should().Equal("Mark as checked on my car", "Remove");
        var first = live.Rows[0];
        menu.Items.OfType<MenuItem>().Single(m => m.Header as string == "Mark as checked on my car")
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        first.IsUnverified.Should().BeFalse();
        row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "UnverifiedMark").IsEffectivelyVisible.Should().BeFalse();

        menu.Close();
        menu.Open(row);
        Dispatcher.UIThread.RunJobs();
        menu.Items.OfType<MenuItem>().Where(m => m.IsVisible).Select(m => m.Header as string)
            .Should().Equal("Mark as not checked", "Remove");
        var count = live.Rows.Count;
        menu.Items.OfType<MenuItem>().Single(m => m.Header as string == "Remove").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        live.Rows.Should().HaveCount(count - 1).And.NotContain(first);
        window.Close();
    }

    [AvaloniaFact]
    public async Task M_key_adds_marker_while_recording()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        await ConnectSimulatorAsync(shell);
        var live = shell.LiveData;
        await live.ApplyPresetCommand.ExecuteAsync("Basics");

        window.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m"); // not recording: nothing happens
        Dispatcher.UIThread.RunJobs();
        live.StatusText.Should().NotBe("Marker added");

        await live.StartCommand.ExecuteAsync(null);
        await Until(() => live.IsPolling, "polling");
        await live.ToggleRecordCommand.ExecuteAsync(null);
        await Until(() => live.IsRecording, "recording");

        window.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
        Dispatcher.UIThread.RunJobs();
        live.StatusText.Should().Be("Marker added");

        await live.StopCommand.ExecuteAsync(null);
        await Until(() => !live.IsRunning && !live.IsEndingRecording, "stopped");
        var file = Directory.GetFiles(Path.Combine(_user, "recordings"), "*.psalive").Should().ContainSingle().Subject;
        LiveRecording.Read(file).Markers.Should().ContainSingle();
        window.Close();
    }

    [AvaloniaFact]
    public void Add_readings_dialog_filters_by_search()
    {
        var shell = Shell();
        var live = shell.LiveData;
        live.ChooseModelCommand.Execute(Edc);
        var vm = AddReadingsViewModel.Build(
            shell.Connection.Vehicles.Single(v => v.Id == "citroen-c4-picasso-b78"), ReadingCatalogFor(shell), Edc, _ => false, _ => false);
        var dialog = new AddReadingsDialog(vm);
        dialog.Show();
        Dispatcher.UIThread.RunJobs();

        var modules = Find<ListBox>(dialog, "ModuleList");
        modules.ItemCount.Should().Be(vm.Modules.Count);
        vm.SelectedModule!.Id.Should().Be("engine");
        var list = Find<ListBox>(dialog, "ReadingList");
        list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "ReadingName").First().Text
            .Should().Be(vm.VisibleReadings[0].Name, "standard readings come first under the engine");

        Find<TextBox>(dialog, "SearchBox").Text = "soot";
        Dispatcher.UIThread.RunJobs();
        var names = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "ReadingName").Select(t => t.Text).ToList();
        names.Should().NotBeEmpty().And.OnlyContain(n => n!.Contains("soot", StringComparison.OrdinalIgnoreCase));
        list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "UnverifiedMark")
            .Should().OnlyContain(m => ToolTip.GetTip(m) as string == UnverifiedTip);

        // Raw values (bytes / text) are behind "Show raw values" (ruling R3).
        Find<TextBox>(dialog, "SearchBox").Text = "";
        var raw = vm.Modules.SelectMany(m => m.Readings).First(r => r.IsRaw);
        vm.SelectedModule = vm.Modules.First(m => m.Readings.Contains(raw));
        Dispatcher.UIThread.RunJobs();
        vm.VisibleReadings.Should().NotContain(raw);
        Find<CheckBox>(dialog, "ShowRawBox").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        vm.VisibleReadings.Should().Contain(raw);
        dialog.Close();
    }

    private static ReadingCatalog ReadingCatalogFor(ShellViewModel _) =>
        ReadingCatalog.Load(TestShell.DataRoot, Path.Combine(TestShell.DataRoot, "vehicles", "citroen-c4-picasso-b78"));

    [AvaloniaFact]
    public void Add_readings_button_adds_the_picked_readings()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        var page = window.GetVisualDescendants().OfType<LiveDataPage>().Single();
        AddReadingsViewModel? shown = null;
        page.ShowAddReadings = d =>
        {
            shown = d;
            d.SearchText = "coolant";
            d.VisibleReadings[0].IsSelected = true;
            return Task.FromResult(true);
        };

        Click(window, Find<Button>(window, "AddReadingsButton"));

        shown.Should().NotBeNull();
        shell.LiveData.Rows.Should().ContainSingle().Which.Name.Should().ContainEquivalentOf("coolant");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Replay_bar_visible_only_in_replay()
    {
        var path = WriteRecording();
        var shell = Shell(pick: () => Task.FromResult<string?>(path));
        var window = ShowWindow(shell, LivePage);
        var bar = Find<Border>(window, "ReplayBar");
        bar.IsEffectivelyVisible.Should().BeFalse();

        Click(window, Find<Button>(window, "ReplayButton"));
        await Until(() => shell.LiveData.Replay is not null, "the recording opens");

        bar.IsEffectivelyVisible.Should().BeTrue();
        TableRows(window).Should().HaveCount(2);
        bar.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).Should().Contain(c => c != null && c.Contains("hill"));
        var slider = Find<Slider>(window, "ReplaySlider");
        slider.Value = 1;
        Dispatcher.UIThread.RunJobs();
        shell.LiveData.Rows[0].ValueText.Should().Be("2250");

        Click(window, Find<Button>(window, "CloseReplayButton"));
        shell.LiveData.Replay.Should().BeNull();
        bar.IsEffectivelyVisible.Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public async Task Graph_ticks_add_series_up_to_four()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        await shell.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");
        Dispatcher.UIThread.RunJobs();
        var graph = Find<LiveGraph>(window, "Graph");
        graph.DrawnSeries.Should().BeEmpty();

        var ticks = window.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Name == "GraphTick").ToList();
        foreach (var tick in ticks.Take(5)) Click(window, tick);

        shell.LiveData.GraphedRows.Should().HaveCount(4);
        ticks[4].IsChecked.Should().BeFalse("the fifth tick is refused");
        Dispatcher.UIThread.RunJobs();
        graph.DrawnSeries.Should().Equal(shell.LiveData.GraphedRows.Select(r => r.Id));

        Click(window, ticks[0]);
        Dispatcher.UIThread.RunJobs();
        ticks[0].IsChecked.Should().BeFalse();
        graph.DrawnSeries.Should().HaveCount(3);
        window.Close();
    }

    /// <summary>Refuses the engine's supplier identification so the engine model cannot be detected.</summary>
    private sealed class NoIdentChannel : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        public NoIdentChannel(IDiagnosticChannel inner) => _inner = inner;
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct) =>
            request is [0x21, 0x80] ? throw new NoResponseException("NO DATA") : _inner.SendAsync(requestId, responseId, request, timeout, ct);
    }

    [AvaloniaFact]
    public async Task Model_banner_shown_until_a_model_is_chosen()
    {
        var inner = CompositionRoot.DefaultChannelFactory(TestShell.DataRoot);
        var shell = Shell(channels: s => new NoIdentChannel(inner(s)));
        var window = ShowWindow(shell, LivePage);
        var banner = Find<Border>(window, "ModelBanner");
        banner.IsEffectivelyVisible.Should().BeFalse();
        await ConnectSimulatorAsync(shell);

        await shell.LiveData.ApplyPresetCommand.ExecuteAsync("DPF");
        await Until(() => shell.LiveData.NeedsModelChoice, "the model cannot be detected");

        banner.IsEffectivelyVisible.Should().BeTrue();
        Click(window, ButtonWithText(banner, Edc));
        shell.LiveData.EngineModel.Should().Be(Edc);
        banner.IsEffectivelyVisible.Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public void Enter_in_the_add_readings_search_box_does_not_add_or_close()
    {
        var shell = Shell();
        var vm = AddReadingsViewModel.Build(
            shell.Connection.Vehicles.Single(v => v.Id == "citroen-c4-picasso-b78"), ReadingCatalogFor(shell), Edc, _ => false, _ => false);
        var dialog = new AddReadingsDialog(vm);
        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        var search = Find<TextBox>(dialog, "SearchBox");
        search.IsFocused.Should().BeTrue("the dialog opens on the search box");
        vm.VisibleReadings[0].IsSelected = true;

        search.Text = "soot";
        dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();

        closed.Should().BeFalse("Enter after typing a search must not press Add");
        dialog.IsVisible.Should().BeTrue();
        search.Text.Should().Be("soot");

        Click(dialog, Find<Button>(dialog, "AddButton")); // Add still works
        Dispatcher.UIThread.RunJobs();
        closed.Should().BeTrue();
    }

    [AvaloniaFact]
    public void Recording_name_box_enter_accepts_and_escape_cancels()
    {
        var box = new RecordingNameDialog("C4 Picasso – DPF check");
        box.Show();
        Dispatcher.UIThread.RunJobs();
        var text = Find<TextBox>(box, "NameBox");
        text.Text.Should().Be("C4 Picasso – DPF check");
        text.SelectionStart.Should().Be(0);
        text.SelectionEnd.Should().Be(text.Text!.Length, "the suggestion is selected, so typing replaces it");
        text.IsFocused.Should().BeTrue();
        text.Text = "Hill climb";
        box.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        box.IsVisible.Should().BeFalse();
        box.Result.Should().Be("Hill climb");

        var cancelled = new RecordingNameDialog("C4 Picasso – Basics");
        cancelled.Show();
        Dispatcher.UIThread.RunJobs();
        cancelled.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        cancelled.IsVisible.Should().BeFalse();
        cancelled.Result.Should().BeNull("Cancel keeps the suggested name");
    }

    [AvaloniaFact]
    public async Task Stop_recording_asks_the_name_and_uses_it()
    {
        var asked = new List<string>();
        var shell = Shell(ask: s => { asked.Add(s); return Task.FromResult<string?>("Hill climb"); });
        var window = ShowWindow(shell, LivePage);
        await ConnectSimulatorAsync(shell);
        var live = shell.LiveData;
        await live.ApplyPresetCommand.ExecuteAsync("Basics");
        await live.StartCommand.ExecuteAsync(null);
        await Until(() => live.IsPolling, "polling");

        Click(window, Find<Button>(window, "RecordButton"));
        await Until(() => live.IsRecording, "recording");
        Find<Border>(window, "RecChip").IsEffectivelyVisible.Should().BeTrue();
        Click(window, Find<Button>(window, "RecordButton"));
        await Until(() => !live.IsRecording && !live.IsEndingRecording, "the recording ends");

        asked.Should().Equal("C4 Picasso – Basics");
        Directory.GetFiles(Path.Combine(_user, "recordings")).Select(Path.GetFileName).Should().Equal("Hill climb.psalive");
        await live.StopCommand.ExecuteAsync(null);
        await Until(() => !live.IsRunning, "stopped");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Closing_the_app_while_recording_keeps_the_suggested_name_without_asking()
    {
        var asked = new List<string>();
        var shell = Shell(ask: s => { asked.Add(s); return Task.FromResult<string?>("Should not be asked"); });
        var window = ShowWindow(shell, LivePage);
        await ConnectSimulatorAsync(shell);
        var live = shell.LiveData;
        await live.ApplyPresetCommand.ExecuteAsync("Basics");
        await live.StartCommand.ExecuteAsync(null);
        await Until(() => live.IsPolling, "polling");
        Click(window, Find<Button>(window, "RecordButton"));
        await Until(() => live.IsRecording, "recording");

        window.Close(); // the window holds itself open while the connection shuts down, then closes
        await Until(() => !window.IsVisible, "the window closes", 10000);

        asked.Should().BeEmpty("no name box while the app closes");
        live.IsRunning.Should().BeFalse();
        Directory.GetFiles(Path.Combine(_user, "recordings")).Select(Path.GetFileName)
            .Should().Equal("C4 Picasso – Basics.psalive");
    }

    [AvaloniaFact]
    public async Task Injector_balance_panel_binds_follows_the_demo_and_hides_for_other_presets()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = Shell();
            var window = ShowWindow(shell, LivePage);
            await ConnectSimulatorAsync(shell);
            var live = shell.LiveData;
            var panel = Find<Border>(window, "InjectorBalancePanel");
            panel.IsEffectivelyVisible.Should().BeFalse("no injector rows yet");

            await live.ApplyPresetCommand.ExecuteAsync("Injectors");
            Dispatcher.UIThread.RunJobs();
            panel.IsEffectivelyVisible.Should().BeTrue();
            window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Should()
                .Contain(new[] { "Injector balance", "Cyl 1", "Cyl 2", "Cyl 3", "Cyl 4" });

            await live.StartCommand.ExecuteAsync(null);
            await Until(() => live.InjectorBalance.Bars.All(b => b.Value.HasValue), "the demo answers for all four");
            await Until(() => live.InjectorBalance.Bars.Single(b => b.IsFurthest).Cylinder == 2, "cylinder 2 sits furthest from zero");
            var bars = window.GetVisualDescendants().OfType<BalanceBar>().ToList();
            bars.Should().HaveCount(4);
            bars.Count(b => b.IsHighlighted).Should().Be(1);
            bars[1].IsHighlighted.Should().BeTrue();
            bars[1].BarRect.Height.Should().BeGreaterThan(0);
            await live.StopCommand.ExecuteAsync(null);
            await Until(() => !live.IsRunning, "stopped");

            foreach (var r in live.Rows.ToList()) live.RemoveRowCommand.Execute(r);
            await live.ApplyPresetCommand.ExecuteAsync("Basics");
            Dispatcher.UIThread.RunJobs();
            panel.IsEffectivelyVisible.Should().BeFalse("Basics has no injector rows");
            window.Close();
        }
        finally { Logger.Sink = previous; }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Graph_reuses_one_plot_and_does_not_pile_up_axes()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        var live = shell.LiveData;
        await live.ApplyPresetCommand.ExecuteAsync("Basics");
        var graph = Find<LiveGraph>(window, "Graph");
        var plot = graph.Plot;
        for (var round = 0; round < 3; round++)
        {
            foreach (var r in live.Rows.Take(4)) live.ToggleGraphCommand.Execute(r);
            Dispatcher.UIThread.RunJobs();
            graph.DrawnSeries.Should().HaveCount(4);
            plot.Axes.GetYAxes().Count().Should().Be(4, "two left and two right, however often it redraws");
            foreach (var r in live.Rows.Take(4)) live.ToggleGraphCommand.Execute(r);
            Dispatcher.UIThread.RunJobs();
            graph.DrawnSeries.Should().BeEmpty();
            plot.Axes.GetYAxes().Count().Should().Be(2);
        }
        graph.Plot.Should().BeSameAs(plot, "one plot is kept; nothing is created and disposed per redraw");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Demo_reads_at_a_realistic_rate()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        await ConnectSimulatorAsync(shell);
        var live = shell.LiveData;
        await live.ApplyPresetCommand.ExecuteAsync("Basics");
        await live.StartCommand.ExecuteAsync(null);
        await Until(() => live.ReadingsPerSecond > 0, "the demo answers", 15000);
        await Task.Delay(1500);
        Dispatcher.UIThread.RunJobs();
        live.ReadingsPerSecond.Should().BeInRange(5, 60, "like a real ELM327, not as fast as the CPU can go");
        await live.StopCommand.ExecuteAsync(null);
        await Until(() => !live.IsRunning, "stopped");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Reading_names_are_not_cut_off_and_have_a_tooltip()
    {
        var shell = Shell();
        var window = ShowWindow(shell, LivePage);
        window.Width = 1180;
        window.Height = 740;
        var live = shell.LiveData;
        live.ChooseModelCommand.Execute(Edc);
        await live.ApplyPresetCommand.ExecuteAsync("DPF");
        Dispatcher.UIThread.RunJobs();

        var names = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name == "ReadingName").ToList();
        names.Should().HaveCount(live.Rows.Count);
        foreach (var n in names)
        {
            ToolTip.GetTip(n).Should().Be(n.Text, "the full name is in the tooltip");
            // Headless text measurement is not real font metrics, so check the settings rather than line counts:
            // the name wraps as far as it needs and is never trimmed (the screenshots show typical names on 1-2 lines).
            n.TextWrapping.Should().Be(TextWrapping.WrapWithOverflow, "wrapped at spaces only, never mid-word");
            n.TextTrimming.Should().Be(TextTrimming.None);
            n.MaxLines.Should().Be(0);
            n.TextLayout.TextLines.Should().OnlyContain(l => !l.HasCollapsed, $"\"{n.Text}\" is cut off");
        }
        window.Close();
    }
    [AvaloniaFact]
    public async Task Auto_record_toggle_and_fault_banner()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var inner = CompositionRoot.DefaultChannelFactory(TestShell.DataRoot);
            Core.Transport.Simulator.LiveSimulatorChannel? sim = null;
            var shell = Shell(channels: s =>
            {
                var ch = inner(s);
                sim = ch as Core.Transport.Simulator.LiveSimulatorChannel;
                return ch;
            });
            var window = ShowWindow(shell, LivePage);
            var live = shell.LiveData;
            var toggle = Find<CheckBox>(window, "AutoRecordToggle");
            var banner = Find<Border>(window, "FaultBanner");
            toggle.IsChecked.Should().BeFalse("off by default");
            ToolTip.GetTip(toggle).Should().Be(LiveDataViewModel.AutoRecordTip);
            banner.IsEffectivelyVisible.Should().BeFalse();

            Click(window, toggle);
            live.AutoRecordOnFault.Should().BeTrue();

            await ConnectSimulatorAsync(shell);
            sim.Should().NotBeNull("the demo channel is the live simulator");
            sim!.EngineLight.Should().BeFalse("demo mode keeps the engine light off");
            await live.ApplyPresetCommand.ExecuteAsync("Basics");
            await live.StartCommand.ExecuteAsync(null);
            await Until(() => live.IsPolling && live.Rows[0].Status == ValueStatus.Ok, "the demo answers");
            await Task.Delay(300); // the first 01 01 (light off) is the baseline
            sim.EngineLight = true;
            await Until(() => banner.IsEffectivelyVisible, "the next 01 01 (within 3 s) sees the engine light", ms: 15000);
            Find<TextBlock>(window, "FaultBannerText").Text.Should().Be(LiveDataViewModel.AutoRecordBanner);
            live.IsRecording.Should().BeTrue();
            Find<Border>(window, "RecChip").IsEffectivelyVisible.Should().BeTrue();

            Click(window, Find<Button>(window, "DismissFaultBannerButton"));
            banner.IsEffectivelyVisible.Should().BeFalse();

            await live.StopCommand.ExecuteAsync(null);
            await Until(() => !live.IsRunning && !live.IsEndingRecording, "stopped");
            var file = Directory.GetFiles(Path.Combine(_user, "recordings"), "*.psalive").Should().ContainSingle().Subject;
            Path.GetFileName(file).Should().Be("C4 Picasso – Auto engine fault.psalive");
            LiveRecording.Read(file).Markers.Should().ContainSingle().Which.Note.Should().Be("Engine light on");
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }

    [Fact]
    public void Legend_labels_stay_distinguishable()
    {
        var injectors = Enumerable.Range(1, 4)
            .Select(n => ($"Correction of injector flow rate cylinder {n}", "mg/stroke")).ToList();

        var labels = LiveGraph.LegendLabels(injectors);

        labels.Should().OnlyHaveUniqueItems();
        labels.Should().OnlyContain(l => l.Length <= LiveGraph.LegendMax);
        for (var n = 1; n <= 4; n++) labels[n - 1].Should().EndWith($"cylinder {n}");
        labels[1].Should().Be("…cylinder 2", "the words all four share are dropped, so the legend fits a narrow graph");

        // With four lines the plot is narrow: labels are kept shorter.
        var fourLong = new[] { "Total weight of soot in the particle filter", "Distance travelled since the last regeneration",
            "Total weight of additive deposited in the particle filter", "Difference in pressure between particulate emission filter input/output" };
        LiveGraph.LegendLabels(fourLong.Select(n => (n, "")).ToList())
            .Should().OnlyHaveUniqueItems().And.OnlyContain(l => l.Length <= LiveGraph.LegendMaxFour);
        // "…in the particle filter" would be just the end of "…soot in the particle filter": not told apart.
        var three = LiveGraph.LegendLabels(fourLong.Take(3).Select(n => (n, "x")).ToList());
        three.Should().OnlyHaveUniqueItems().And.OnlyContain(l => l.Length <= LiveGraph.LegendMax);
        three[0].Should().Contain("soot");
        three[2].Should().Contain("additive");

        // Short names keep their units; names that differ only at the start are shortened in the middle.
        LiveGraph.LegendLabels(new[] { ("Engine speed", "rpm") }).Should().Equal("Engine speed (rpm)");
        var sameEnd = LiveGraph.LegendLabels(new[]
        {
            ("Left bank exhaust gas temperature sensor reading", "°C"),
            ("Right bank exhaust gas temperature sensor reading", "°C"),
        });
        sameEnd.Should().OnlyHaveUniqueItems().And.OnlyContain(l => l.Length <= LiveGraph.LegendMax);
        sameEnd[0].Should().StartWith("Left");
        sameEnd[1].Should().StartWith("Right");
    }
}
