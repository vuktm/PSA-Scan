using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsaScan.Presentation;
using static PsaScan.App.Tests.PageTestHelpers;

namespace PsaScan.App.Tests;

public class FaultsPageTests
{
    internal static async Task ScanAllAsync(ShellViewModel shell)
    {
        await ConnectSimulatorAsync(shell);
        await shell.Faults.ScanAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
    }

    private static string RowText(Window window, string moduleName)
    {
        var row = window.GetVisualDescendants().OfType<Expander>()
            .Single(e => e.Name == "ModuleRow" && ((ModuleRowViewModel)e.DataContext!).Name == moduleName);
        return string.Join(" | ", row.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
    }

    [AvaloniaFact]
    public void Faults_ShowsColumnHeader()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");

        var header = window.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "ColumnHeader");
        header.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)
            .Should().Equal("Module", "Status", "Codes");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_ScanAll_ShowsDemoResults()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        await ScanAllAsync(shell);

        var rows = shell.Faults.Modules;
        rows.Single(m => m.Name.Contains("Engine")).StatusText.Should().Be("1 fault(s)");
        RowText(window, rows.Single(m => m.Name.Contains("Engine")).Name).Should().Contain("1 fault(s)").And.Contain("P2463");
        RowText(window, rows.Single(m => m.Name.Contains("BSI")).Name).Should().Contain("No faults");
        var abs = rows.Single(m => m.Name.Contains("ABS"));
        RowText(window, abs.Name).Should().Contain("1 fault(s)").And.Contain("C1A02");
        rows.Where(m => m.StatusText == "No response").Should().NotBeEmpty();
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_UnverifiedTagShown()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        await ConnectSimulatorAsync(shell);

        var expanders = window.GetVisualDescendants().OfType<Expander>().Where(e => e.Name == "ModuleRow").ToList();
        expanders.Should().HaveCount(shell.Faults.Modules.Count).And.NotBeEmpty();
        foreach (var e in expanders)
        {
            var vm = (ModuleRowViewModel)e.DataContext!;
            var tag = e.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "UnverifiedTag");
            tag.IsEffectivelyVisible.Should().Be(vm.IsUnverified);
        }
        shell.Faults.Modules.Should().Contain(m => m.IsUnverified);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_ClearAll_DeclinedSendsNothing()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        await ConnectSimulatorAsync(shell);

        await shell.Faults.ClearAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        shell.Faults.Status.Should().Be("Nothing was cleared.");
        shell.Log.Entries.Select(e => Convert.ToHexString(e.Data)).Should().NotContain(h => h.Contains("14FFFFFF"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_ClearAll_ConfirmedSendsClear()
    {
        var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(true),
            a => a(), () => Array.Empty<string>(), userFolder: TestShell.UserFolder);
        var window = ShowWindow(shell, "Faults");
        await ConnectSimulatorAsync(shell);

        await shell.Faults.ClearAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        shell.Log.Entries.Select(e => Convert.ToHexString(e.Data)).Should().Contain(h => h.Contains("14FFFFFF"));
        window.Close();
    }

    [AvaloniaFact]
    public void Faults_Buttons_ArePresent()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        var texts = window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).ToList();
        texts.Should().Contain(new[] { "Scan all", "Clear selected", "Clear all", "Save report", "Cancel" });
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_DarkTheme_ChipsUseThemeBrushes()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        var app = Application.Current!;
        try
        {
            app.RequestedThemeVariant = ThemeVariant.Dark;
            await ScanAllAsync(shell);

            var engine = shell.Faults.Modules.Single(m => m.Name.Contains("Engine"));
            var row = window.GetVisualDescendants().OfType<Expander>()
                .Single(e => e.Name == "ModuleRow" && ReferenceEquals(e.DataContext, engine));
            var chip = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "StatusChip");
            var text = chip.GetVisualDescendants().OfType<TextBlock>().Single();

            app.TryGetResource("ChipCriticalBackgroundBrush", ThemeVariant.Dark, out var darkBg).Should().BeTrue();
            app.TryGetResource("ChipCriticalBackgroundBrush", ThemeVariant.Light, out var lightBg).Should().BeTrue();
            app.TryGetResource("TextPrimaryBrush", ThemeVariant.Dark, out var darkFg).Should().BeTrue();
            app.TryGetResource("TextPrimaryBrush", ThemeVariant.Light, out var lightFg).Should().BeTrue();

            ((ISolidColorBrush)chip.Background!).Color.Should().Be(((ISolidColorBrush)darkBg!).Color)
                .And.NotBe(((ISolidColorBrush)lightBg!).Color);
            ((ISolidColorBrush)text.Foreground!).Color.Should().Be(((ISolidColorBrush)darkFg!).Color)
                .And.NotBe(((ISolidColorBrush)lightFg!).Color);
        }
        finally
        {
            app.RequestedThemeVariant = ThemeVariant.Default;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Faults_NoBindingErrors()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = TestShell.Build();
            var window = ShowWindow(shell, "Faults");
            await ScanAllAsync(shell);
            foreach (var e in window.GetVisualDescendants().OfType<Expander>().Where(e => e.Name == "ModuleRow"))
                e.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            var details = string.Join(" ", window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            details.Should().Contain("P2463").And.Contain("Current");
            Go(window, shell, "Vehicle");
            Go(window, shell, "Faults");
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Faults_TickEngineThenClearSelected_SendsClearOnlyToEngine()
    {
        var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(true),
            a => a(), () => Array.Empty<string>(), userFolder: TestShell.UserFolder);
        var window = ShowWindow(shell, "Faults");
        await ScanAllAsync(shell);

        var engine = shell.Faults.Modules.Single(m => m.Name.Contains("Engine"));
        var row = window.GetVisualDescendants().OfType<Expander>()
            .Single(e => e.Name == "ModuleRow" && ReferenceEquals(e.DataContext, engine));
        var box = row.GetVisualDescendants().OfType<CheckBox>().Single();
        var expandedBefore = row.IsExpanded;

        var centre = box.TranslatePoint(new Point(box.Bounds.Width / 2, box.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        engine.IsSelected.Should().BeTrue();
        row.IsExpanded.Should().Be(expandedBefore);
        shell.Faults.Modules.Where(m => m.IsSelected).Should().ContainSingle();

        var before = shell.Log.Entries.Count;
        await shell.Faults.ClearSelectedCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        var requests = shell.Log.Entries.Skip(before)
            .Where(e => e.Direction == PsaScan.Core.Logging.TrafficDirection.Request).ToList();
        var clears = requests.Where(e => Convert.ToHexString(e.Data).Contains("14FFFFFF")).ToList();
        clears.Should().NotBeEmpty();
        clears.Select(e => e.CanId).Distinct().Should().Equal(engine.Module.RequestId);
        window.Close();
    }

    /// <summary>Simulator that stops answering (until cancelled) once <see cref="Hold"/> is set.</summary>
    private sealed class GatedChannel : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        public volatile bool Hold;
        public GatedChannel(IDiagnosticChannel inner) => _inner = inner;
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            if (Hold) await Task.Delay(Timeout.Infinite, ct);
            return await _inner.SendAsync(requestId, responseId, request, timeout, ct);
        }
    }

    [AvaloniaFact]
    public async Task Faults_Cancel_DisabledWhenIdle_EndsScan_AndScanWorksAgain()
    {
        GatedChannel? gate = null;
        var inner = CompositionRoot.DefaultChannelFactory(TestShell.DataRoot);
        var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(false),
            a => Dispatcher.UIThread.Post(a), () => Array.Empty<string>(),   // like the real app: marshal to the UI thread
            s => gate = new GatedChannel(inner(s)), userFolder: TestShell.UserFolder);
        var window = ShowWindow(shell, "Faults");
        await ConnectSimulatorAsync(shell);
        var cancel = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Cancel");
        var scan = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Scan all");

        cancel.IsEffectivelyEnabled.Should().BeFalse();
        scan.IsEffectivelyEnabled.Should().BeTrue();

        gate!.Hold = true;
        var running = shell.Faults.ScanAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        shell.Faults.IsBusy.Should().BeTrue();
        cancel.IsEffectivelyEnabled.Should().BeTrue();
        scan.IsEffectivelyEnabled.Should().BeFalse();

        cancel.Command!.Execute(null);
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();

        shell.Faults.Status.Should().Be("Cancelled");
        shell.Faults.IsBusy.Should().BeFalse();
        cancel.IsEffectivelyEnabled.Should().BeFalse();
        scan.IsEffectivelyEnabled.Should().BeTrue();

        gate.Hold = false;
        await shell.Faults.ScanAllCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        shell.Faults.Status.Should().StartWith("Scan finished");
        shell.Faults.Modules.Single(m => m.Name.Contains("Engine")).StatusText.Should().Be("1 fault(s)");
        window.Close();
    }

    internal static void Click(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    internal static Expander ExpandRow(Window window, ModuleRowViewModel module)
    {
        var row = window.GetVisualDescendants().OfType<Expander>()
            .Single(e => e.Name == "ModuleRow" && ReferenceEquals(e.DataContext, module));
        row.IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        return row;
    }

    [AvaloniaFact]
    public async Task Faults_RepairInfo_OnEngineRow_OpensDocsPage()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = TestShell.Build();
            var window = ShowWindow(shell, "Faults");
            await ScanAllAsync(shell);
            var engine = shell.Faults.Modules.Single(m => m.Name.Contains("Engine"));
            var row = ExpandRow(window, engine);

            var button = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RepairInfo");
            button.Content.Should().Be("Repair info");
            Click(window, button);

            shell.SelectedNav.Title.Should().Be("Docs");
            Find<Panel>(window, "DocsPage").IsEffectivelyVisible.Should().BeTrue();
            Find<Panel>(window, "FaultsPage").IsEffectivelyVisible.Should().BeFalse();
            shell.Docs.Lookup.Should().NotBeNull();
            shell.Docs.Lookup!.Code.Should().Be("P2463");
            shell.Docs.Lookup.ModuleName.Should().Be(engine.Name);
            // From data/docs/search-rules.json ("particulate" -> "particle filter"): the composition root loaded the rules.
            shell.Docs.Lookup.SearchText.Should().Be("particle filter");
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Faults_CodeLink_OpensDocsPageForThatCode()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell, "Faults");
        await ScanAllAsync(shell);
        var abs = shell.Faults.Modules.Single(m => m.Name.Contains("ABS"));
        var row = ExpandRow(window, abs);

        var link = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CodeLink");
        link.GetVisualDescendants().OfType<TextBlock>().Single().Text.Should().Be("C1A02");
        Click(window, link);

        shell.SelectedNav.Title.Should().Be("Docs");
        shell.Docs.Lookup!.Code.Should().Be("C1A02");
        shell.Docs.Lookup.ModuleName.Should().Be(abs.Name);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Faults_ShowSnapshot_OnEngineFault_ListsValuesWithWarning()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        var user = Path.Combine(Path.GetTempPath(), "psascan-snap-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Own settings folder: the engine type chosen here must not leak into other tests.
            var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(false),
                a => a(), () => Array.Empty<string>(), userFolder: user);
            var window = ShowWindow(shell, "Faults");
            await ScanAllAsync(shell);
            var engine = shell.Faults.Modules.Single(m => m.Name.Contains("Engine"));
            var row = ExpandRow(window, engine);

            var button = row.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ShowSnapshot");
            button.Content.Should().Be("Show snapshot");
            button.IsEffectivelyVisible.Should().BeTrue();
            button.IsEffectivelyEnabled.Should().BeFalse();
            ToolTip.GetTip(button).Should().Be("Choose engine type in Live data first");

            shell.LiveData.ChooseModelCommand.Execute("EDC17C10_BR2");   // as on the Live data page
            Dispatcher.UIThread.RunJobs();
            button.IsEffectivelyEnabled.Should().BeTrue();

            Click(window, button);
            await WaitUntil(() => !shell.Faults.IsBusy && engine.FaultRows[0].Snapshot.Count > 0);

            var panel = row.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SnapshotPanel");
            panel.IsEffectivelyVisible.Should().BeTrue();
            var texts = panel.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            texts.Should().Contain("Snapshot (stored when the fault appeared)")
                .And.Contain("Engine speed").And.Contain("2150 rpm").And.Contain("Pressure in the rail");
            var warnings = panel.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == "⚠").ToList();
            warnings.Should().HaveCount(9);
            ToolTip.GetTip(warnings[0]).Should().Be("From the public PSA-RE list, not yet checked on your car");

            // Other modules' faults have no snapshot button.
            var abs = ExpandRow(window, shell.Faults.Modules.Single(m => m.Name.Contains("ABS")));
            abs.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ShowSnapshot").IsEffectivelyVisible.Should().BeFalse();
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
            if (Directory.Exists(user)) Directory.Delete(user, true);
        }
        sink.Errors.Should().BeEmpty();
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        done().Should().BeTrue();
    }
}
