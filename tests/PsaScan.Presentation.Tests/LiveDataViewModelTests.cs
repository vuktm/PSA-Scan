using FluentAssertions;
using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;
using PsaScan.Presentation;
using PsaScan.Presentation.LiveData;
using PsaScan.Presentation.Settings;

namespace PsaScan.Presentation.Tests;

public class LiveDataViewModelTests
{
    private const string Edc = "EDC17C10_BR2";
    private static readonly string[] Basics = { "obd.010C", "obd.0105", "obd.010B", "obd.0110", "obd.0104", "obd.0142", "obd.0123" };

    /// <summary>Time moves only when told to. Local time is UTC so file names are predictable.</summary>
    public sealed class ManualClock : TimeProvider
    {
        private readonly object _lock = new();
        private DateTimeOffset _now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by) { lock (_lock) _now += by; }
    }

    /// <summary>Hides PIDs from the 01 00/20/40/60 support bitmaps; optionally refuses every OBD request.</summary>
    private sealed class PidMaskChannel : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        private readonly HashSet<int> _hidden;
        public bool ObdSilent { get; set; }
        public List<string> Sent { get; } = new();
        public PidMaskChannel(IDiagnosticChannel inner, params int[] hidden) => (_inner, _hidden) = (inner, hidden.ToHashSet());
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            lock (Sent) Sent.Add($"{requestId:X3}:{Convert.ToHexString(request)}");
            if (requestId == 0x7E0 && request is [0x01, _] && ObdSilent) throw new NoResponseException("NO DATA");
            if (requestId == 0x7E0 && request is [0x01, var pid] && _hidden.Contains(pid)) throw new NoResponseException("NO DATA");
            var r = await _inner.SendAsync(requestId, responseId, request, timeout, ct);
            if (requestId == 0x7E0 && request is [0x01, var range] && range % 0x20 == 0 && r.Length == 6)
            {
                r = r.ToArray();
                foreach (var h in _hidden.Where(h => h > range && h <= range + 0x20 && h % 0x20 != 0))
                {
                    var k = h - range;
                    r[2 + (k - 1) / 8] &= (byte)~(0x80 >> ((k - 1) % 8));
                }
            }
            return r;
        }
    }

    /// <summary>Refuses the engine's supplier identification (21 80) so the model cannot be detected.</summary>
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

    /// <summary>Accepts the header, then fails every later write (like a full disk).</summary>
    private sealed class DiskFullStream : MemoryStream
    {
        private bool _headerDone;
        public override void Flush()
        {
            if (_headerDone) throw new IOException("disk full");
            _headerDone = true;
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_headerDone) throw new IOException("disk full");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_headerDone) throw new IOException("disk full");
            base.Write(buffer);
        }
    }

    private static Rig LiveRig(ManualClock clock, Func<IDiagnosticChannel, IDiagnosticChannel>? wrap = null,
        Func<string, Stream>? openRecordingFile = null) =>
        new(realDatabase: true, live: true, clock: clock, wrap: wrap, openRecordingFile: openRecordingFile);

    private static async Task ConnectAsync(Rig rig)
    {
        rig.Connection.AdapterKind = AdapterKind.Simulator;
        await rig.Connection.ConnectCommand.ExecuteAsync(null);
        rig.Connection.IsConnected.Should().BeTrue(rig.Connection.Status);
        rig.Connection.SelectedVehicle.Should().NotBeNull();
    }

    private static async Task Eventually(Func<bool> condition, string because, int ms = 5000)
    {
        for (var waited = 0; waited < ms && !condition(); waited += 10) await Task.Delay(10);
        condition().Should().BeTrue(because);
    }

    private static LiveReadingRowViewModel Row(LiveDataViewModel vm, string id) => vm.Rows.Single(r => r.Id == id);

    [Fact]
    public async Task Basics_preset_adds_rows()
    {
        using var rig = new Rig(realDatabase: true);
        var vm = rig.LiveData;

        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        vm.Rows.Select(r => r.Id).Should().Equal(Basics);
        Row(vm, "obd.010C").Name.Should().Be("Engine speed");
        Row(vm, "obd.010C").ValueText.Should().Be("–");

        // Applying it again adds nothing twice.
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        vm.Rows.Should().HaveCount(Basics.Length);
    }

    [Fact]
    public async Task Start_updates_values()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        await vm.StartCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeTrue(vm.StatusText);
        vm.EngineModel.Should().Be(Edc);
        rig.Settings.ModelFor(Rig.Vin, "engine").Should().Be(Edc, "the detected model is stored per VIN");
        rig.Connection.IsOperationRunning.Should().BeTrue();

        var rpm = Row(vm, "obd.010C");
        await Eventually(() => rpm.Status == ValueStatus.Ok, "the first cycle is shown at once");
        var first = rpm.ValueText;
        first.Should().Be("780", "the simulator idles at 780 rpm at t = 0");

        // Time moves on in steps (a cycle straddling one step is stamped after it, so a single jump may still show 780).
        for (var step = 0; step < 100 && rpm.ValueText == first; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(20);
        }
        rpm.ValueText.Should().NotBe(first, "values move with the simulator's clock");
        rpm.Max.Should().BeGreaterThan(780);
        rpm.Min.Should().Be(780);
        rpm.History.Points.Should().NotBeEmpty();

        await vm.StopCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeFalse();
        rig.Connection.IsOperationRunning.Should().BeFalse();
        rig.Log.Entries.Where(e => e.Direction == Core.Logging.TrafficDirection.Request && e.CanId != 0)
            .Should().OnlyContain(e => LiveRequestPlan.IsAllowed(e.Data) || e.Data.SequenceEqual(new byte[] { 0x09, 0x02 }));
    }

    [Fact]
    public async Task Unverified_rows_flagged_until_checked()
    {
        using var rig = new Rig(realDatabase: true);
        var vm = rig.LiveData;

        // Not connected: the DPF preset needs the engine model, so the picker is offered.
        await vm.ApplyPresetCommand.ExecuteAsync("DPF");
        vm.Rows.Should().BeEmpty();
        vm.NeedsModelChoice.Should().BeTrue();
        vm.ModelChoices.Should().Equal("EDC17C10_BR2", "HDI_SID807_BR2");

        vm.ChooseModelCommand.Execute(Edc);
        vm.NeedsModelChoice.Should().BeFalse();
        await vm.ApplyPresetCommand.ExecuteAsync("DPF");

        vm.Rows.Select(r => r.Id).Should().Equal(
            "engine.EDC17C10_BR2.lidCB.TOTAL_WEIGHT_SOOT_PARTICLE_FILTER",
            "engine.EDC17C10_BR2.lidCB.DIFFERENCE_PRESSURE_BETWEEN_PARTICULATE_EMISSION",
            "engine.EDC17C10_BR2.lidCB.DISTANCE_TRAVELLED_SINCE_LAST_REGENERATION",
            "engine.EDC17C10_BR2.lidCB.STATUS_REGENERATION",
            "engine.EDC17C10_BR2.lidCA.LOW_ADDITIVE_LEVEL_REACHED",
            "engine.EDC17C10_BR2.lidD1.QUANTITY_ADDITIVE");
        var soot = vm.Rows[0];
        soot.IsUnverified.Should().BeTrue("PSA-RE readings are unverified");
        soot.ModuleName.Should().Be("Engine (ECU)");

        vm.ToggleCheckedCommand.Execute(soot);
        soot.IsChecked.Should().BeTrue();
        soot.IsUnverified.Should().BeFalse();
        rig.Settings.IsChecked(soot.Id).Should().BeTrue();

        vm.ToggleCheckedCommand.Execute(soot);
        soot.IsUnverified.Should().BeTrue();
        rig.Settings.IsChecked(soot.Id).Should().BeFalse();
    }

    [Fact]
    public async Task Settings_that_cannot_be_saved_are_reported_once_and_kept()
    {
        using var rig = new Rig(realDatabase: true);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        // settings.json turns into a folder: every save fails (like a read-only or locked settings folder).
        File.Delete(Path.Combine(rig.SettingsFolder, "settings.json"));
        Directory.CreateDirectory(Path.Combine(rig.SettingsFolder, "settings.json"));

        vm.ToggleCheckedCommand.Execute(vm.Rows[0]);

        vm.Rows[0].IsChecked.Should().BeTrue();
        rig.Settings.IsChecked(vm.Rows[0].Id).Should().BeTrue("kept in memory");
        vm.StatusText.Should().StartWith("Settings couldn't be saved: ");
        vm.StatusText = "";
        vm.ToggleCheckedCommand.Execute(vm.Rows[1]);
        vm.StatusText.Should().BeEmpty("told once, not on every change");

        Directory.Delete(Path.Combine(rig.SettingsFolder, "settings.json"));
        vm.ToggleCheckedCommand.Execute(vm.Rows[2]);
        rig.Settings.LastSaveError.Should().BeNull();
        new UserSettingsStore(rig.SettingsFolder).IsChecked(vm.Rows[0].Id).Should().BeTrue("the retry saved the earlier change");
    }

    [Fact]
    public void Settings_problem_at_startup_shows_in_live_status()
    {
        var folder = Path.Combine(Path.GetTempPath(), "psa-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(folder, "a file where the settings folder should be");
        try
        {
            using var rig = new Rig(realDatabase: true);
            var vm = new LiveDataViewModel(rig.Connection, Rig.LiveCatalog, new UserSettingsStore(folder),
                LivePresets.Load(Path.Combine(Rig.B78Folder, "live-presets.json")), EcuSupplierMap.Load(Rig.B78Folder),
                rig.RecordingsFolder, rig.Saver, () => Task.FromResult<string?>(null), n => Task.FromResult<string?>(n), a => a());
            vm.StatusText.Should().StartWith("Settings couldn't be saved: ");
        }
        finally { File.Delete(folder); }
    }

    [Fact]
    public async Task Checked_state_persists_via_settings()
    {
        using var rig = new Rig(realDatabase: true);
        rig.LiveData.ChooseModelCommand.Execute(Edc);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Injectors");
        var row = rig.LiveData.Rows.First(r => r.Id.EndsWith("CYLINDER_2", StringComparison.Ordinal));
        rig.LiveData.ToggleCheckedCommand.Execute(row);

        // A fresh store on the same folder (next app start) sees the tick.
        var again = new UserSettingsStore(rig.SettingsFolder);
        again.IsChecked(row.Id).Should().BeTrue();
        var vm2 = new LiveDataViewModel(rig.Connection, Rig.LiveCatalog, again,
            LivePresets.Load(Path.Combine(Rig.B78Folder, "live-presets.json")), EcuSupplierMap.Load(Rig.B78Folder),
            rig.RecordingsFolder, rig.Saver, () => Task.FromResult<string?>(null), n => Task.FromResult<string?>(n), a => a());
        vm2.ChooseModelCommand.Execute(Edc);
        await vm2.ApplyPresetCommand.ExecuteAsync("Injectors");
        var row2 = vm2.Rows.Single(r => r.Id == row.Id);
        row2.IsChecked.Should().BeTrue();
        row2.IsUnverified.Should().BeFalse();
        vm2.Rows.First(r => r.Id.EndsWith("CYLINDER_1", StringComparison.Ordinal)).IsUnverified.Should().BeTrue();
    }

    [Fact]
    public async Task Fifth_graph_tick_refused()
    {
        using var rig = new Rig(realDatabase: true);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        for (var i = 0; i < 4; i++) vm.ToggleGraphCommand.Execute(vm.Rows[i]);
        vm.GraphedRows.Should().HaveCount(4);

        vm.ToggleGraphCommand.Execute(vm.Rows[4]);
        vm.GraphedRows.Should().HaveCount(4);
        vm.Rows[4].IsGraphed.Should().BeFalse();
        vm.StatusText.Should().Contain("up to 4");

        vm.ToggleGraphCommand.Execute(vm.Rows[0]);
        vm.Rows[0].IsGraphed.Should().BeFalse();
        vm.ToggleGraphCommand.Execute(vm.Rows[4]);
        vm.GraphedRows.Should().Equal(vm.Rows[1], vm.Rows[2], vm.Rows[3], vm.Rows[4]);

        vm.RemoveRowCommand.Execute(vm.Rows[2]);
        vm.GraphedRows.Should().HaveCount(3);
        vm.Rows.Should().HaveCount(Basics.Length - 1);
    }

    [Fact]
    public async Task Record_writes_file_with_markers()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.ApplyPresetCommand.ExecuteAsync("DPF");
        await vm.StartCommand.ExecuteAsync(null);

        vm.ToggleRecordCommand.CanExecute(null).Should().BeTrue();
        vm.MarkCommand.CanExecute(null).Should().BeFalse("marking needs a recording");
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue(vm.StatusText);
        await Task.Delay(100);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Eventually(() => vm.RecordingElapsed >= TimeSpan.FromSeconds(2), "elapsed time follows the clock");
        vm.MarkCommand.Execute("rail pressure dip");
        await Task.Delay(100);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeFalse();
        await vm.StopCommand.ExecuteAsync(null);

        var file = Directory.GetFiles(rig.RecordingsFolder).Should().ContainSingle().Subject;
        Path.GetFileName(file).Should().Be("Engine speed + 12 more.psalive".Insert(0, "C4 Picasso – "));
        var rec = LiveRecording.Read(file);
        rec.Header.Vin.Should().Be(Rig.Vin);
        rec.Header.AppVersion.Should().NotBeNullOrEmpty();
        rec.Header.Readings.Select(r => r.Id).Should().BeEquivalentTo(vm.Rows.Select(r => r.Id));
        rec.Header.Readings.Should().OnlyContain(r => !r.Checked);
        rec.Samples.Should().NotBeEmpty();
        rec.Markers.Should().ContainSingle().Which.Note.Should().Be("rail pressure dip");

        // Export CSV works for the last recording too.
        await vm.ExportCsvCommand.ExecuteAsync(null);
        rig.Saver.Saved.Should().ContainSingle().Which.Name.Should().Be("C4 Picasso – Engine speed + 12 more.csv");
        rig.Saver.Saved[0].Content.Should().StartWith("time,");
    }

    [Fact]
    public async Task Disconnect_stops_and_closes_recording()
    {
        var clock = new ManualClock();
        FlakyChannel? flaky = null;
        using var rig = LiveRig(clock, ch => flaky = new FlakyChannel(ch));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue();
        await Task.Delay(50);

        flaky!.DisconnectAfter = 0;

        await Eventually(() => !vm.IsRunning, "an unplugged adapter stops polling");
        await Eventually(() => !rig.Connection.IsConnected, "the connection is marked lost");
        vm.IsRecording.Should().BeFalse();
        vm.StatusText.Should().Be("Adapter disconnected");
        rig.Connection.IsOperationRunning.Should().BeFalse();
        Row(vm, "obd.010C").Status.Should().Be(ValueStatus.NoAnswer, "the poller's final cycle is shown");

        var file = Directory.GetFiles(rig.RecordingsFolder).Single();
        LiveRecording.Read(file).WasTruncated.Should().BeFalse("the recording was closed properly");
    }

    [Fact]
    public async Task Replay_loads_file_and_slider_moves_values()
    {
        using var rig = new Rig(realDatabase: true);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        var t0 = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(rig.RecordingsFolder);
        var path = Path.Combine(rig.RecordingsFolder, "drive.psalive");
        var header = new RecordingHeader("1.0", Rig.Vin, "ELM327", t0, new List<RecordedReading>
        {
            new("obd.010C", "Engine speed", "rpm", "obd", false, false),
            new("someone.else.X", "Mystery value", "bar", "psa-re", false, true),
        });
        await using (var w = LiveRecordingWriter.Create(path, header))
        {
            foreach (var (s, rpm) in new[] { (0, 800.0), (1, 1500.0), (2, 2500.0) })
            {
                var t = t0.AddSeconds(s);
                w.Add(new[]
                {
                    new LiveSample(t, "obd.010C", new byte[] { 1, 2 }, new DecodedValue("obd.010C", ValueStatus.Ok, rpm, null, "rpm")),
                    new LiveSample(t, "someone.else.X", null, new DecodedValue("someone.else.X", ValueStatus.NoAnswer, null, null, "bar")),
                });
                if (s == 1) w.AddMarker(new Marker(t, "here"));
            }
        }
        rig.PickedRecording = path;

        await vm.OpenReplayCommand.ExecuteAsync(null);

        vm.IsRunning.Should().BeFalse();
        var replay = vm.Replay.Should().NotBeNull().And.Subject.As<ReplayViewModel>();
        vm.Rows.Select(r => r.Name).Should().Equal("Engine speed", "Mystery value");
        vm.Rows[1].IsChecked.Should().BeTrue("the header says it was checked");
        replay.Markers.Should().ContainSingle().Which.Note.Should().Be("here");

        replay.Position = 0;
        vm.Rows[0].ValueText.Should().Be("800");
        vm.Rows[1].ValueText.Should().Be("no answer");
        replay.Position = 0.5;
        vm.Rows[0].ValueText.Should().Be("1500");
        vm.Rows[0].Max.Should().Be(1500);
        replay.Position = 1;
        vm.Rows[0].ValueText.Should().Be("2500");
        vm.Rows[0].Min.Should().Be(800);
        vm.Rows[0].History.Points.Select(p => p.Value).Should().Equal(800, 1500, 2500);

        replay.JumpToMarkerCommand.Execute(replay.Markers[0]);
        replay.Position.Should().BeApproximately(0.5, 1e-9);
        vm.Rows[0].ValueText.Should().Be("1500");

        await vm.ExportCsvCommand.ExecuteAsync(null);
        rig.Saver.Saved.Should().ContainSingle().Which.Name.Should().Be("drive.csv");
        rig.Saver.Saved[0].Content.Should().StartWith("time,Engine speed (rpm),Mystery value (bar),marker");

        vm.CloseReplayCommand.Execute(null);
        vm.Replay.Should().BeNull();
        vm.Rows.Select(r => r.Id).Should().Equal(Basics, "the live rows come back");
    }

    [Fact]
    public async Task Opening_replay_stops_live_polling()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeTrue();

        Directory.CreateDirectory(rig.RecordingsFolder);
        var path = Path.Combine(rig.RecordingsFolder, "x.psalive");
        await using (LiveRecordingWriter.Create(path, new RecordingHeader("1", null, "sim", clock.GetUtcNow(),
                         new List<RecordedReading> { new("obd.010C", "Engine speed", "rpm", "obd", false, false) }))) { }
        rig.PickedRecording = path;
        await vm.OpenReplayCommand.ExecuteAsync(null);

        vm.IsRunning.Should().BeFalse();
        rig.Connection.IsOperationRunning.Should().BeFalse();
        vm.Replay.Should().NotBeNull();
    }

    private const string EngineRow = "engine.EDC17C10_BR2.lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_1";

    [Fact]
    public async Task Model_choice_needed_when_detection_fails()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, ch => new NoIdentChannel(ch));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        vm.AddReadings(new[] { EngineRow }); // only an engine-model reading: nothing can be read without the model

        await vm.StartCommand.ExecuteAsync(null);

        vm.NeedsModelChoice.Should().BeTrue();
        vm.ModelChoices.Should().Equal("EDC17C10_BR2", "HDI_SID807_BR2");
        vm.IsRunning.Should().BeFalse();
        rig.Connection.IsOperationRunning.Should().BeFalse();
        vm.EngineModel.Should().BeNull();

        vm.ChooseModelCommand.Execute(Edc);
        vm.EngineModel.Should().Be(Edc);
        vm.NeedsModelChoice.Should().BeFalse();
        rig.Settings.ModelFor(Rig.Vin, "engine").Should().Be(Edc);

        await vm.StartCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeTrue("the chosen model is used without detecting again");
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Start_with_unknown_model_polls_standard_rows()
    {
        var clock = new ManualClock();
        PidMaskChannel? spy = null;
        using var rig = LiveRig(clock, ch => spy = new PidMaskChannel(new NoIdentChannel(ch)));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        vm.AddReadings(new[] { EngineRow });

        await vm.StartCommand.ExecuteAsync(null);

        vm.IsRunning.Should().BeTrue(vm.StatusText);
        vm.EngineModel.Should().BeNull();
        vm.NeedsModelChoice.Should().BeTrue("the picker stays available for the engine rows");
        var rpm = Row(vm, "obd.010C");
        await Eventually(() => rpm.Status == ValueStatus.Ok, "standard readings are polled without a model");
        var engineRow = Row(vm, EngineRow);
        engineRow.ValueText.Should().Be("choose engine type");
        engineRow.Status.Should().BeNull();
        lock (spy!.Sent) spy.Sent.Should().NotContain(x => x.StartsWith("6A8:21C9", StringComparison.Ordinal),
            "engine model rows are not in the poll plan");
        await vm.StopCommand.ExecuteAsync(null);
    }

    /// <summary>Ignores cancellation (like a slow adapter) and holds every send until released.</summary>
    private sealed class StubbornChannel : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiting;
        public volatile bool Hold;
        public bool Waiting => Volatile.Read(ref _waiting) > 0;
        public StubbornChannel(IDiagnosticChannel inner) => _inner = inner;
        public void Release() { Hold = false; _release.TrySetResult(); }
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            if (Hold)
            {
                Interlocked.Increment(ref _waiting);
                await _release.Task;
            }
            return await _inner.SendAsync(requestId, responseId, request, timeout, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stop_during_start_phase_does_not_touch_replay_rows()
    {
        var clock = new ManualClock();
        StubbornChannel? slow = null;
        using var rig = LiveRig(clock, ch => slow = new StubbornChannel(ch));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        var t0 = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(rig.RecordingsFolder);
        var path = Path.Combine(rig.RecordingsFolder, "drive.psalive");
        await using (var w = LiveRecordingWriter.Create(path, new RecordingHeader("1.0", Rig.Vin, "ELM327", t0, new List<RecordedReading>
        {
            new("obd.010C", "Engine speed", "rpm", "obd", false, false),
        })))
            w.Add(new[] { new LiveSample(t0, "obd.010C", new byte[] { 1, 2 }, new DecodedValue("obd.010C", ValueStatus.Ok, 800, null, "rpm")) });
        rig.PickedRecording = path;

        slow!.Hold = true;
        var start = vm.StartCommand.ExecuteAsync(null); // blocks in model detection
        await Eventually(() => slow.Waiting, "the start phase is waiting for the car");

        await vm.OpenReplayCommand.ExecuteAsync(null); // stops the start, then shows the recording
        var replay = vm.Replay.Should().NotBeNull().And.Subject.As<ReplayViewModel>();
        replay.Position = 0;
        var status = vm.StatusText;
        status.Should().StartWith("Replaying");
        vm.Rows.Select(r => r.Id).Should().Equal("obd.010C");
        vm.Rows[0].ValueText.Should().Be("800");

        slow.Release();
        await start;

        vm.IsRunning.Should().BeFalse();
        rig.Connection.IsOperationRunning.Should().BeFalse();
        vm.StatusText.Should().Be(status, "the cancelled start must not write the status line later");
        vm.Rows.Select(r => r.Id).Should().Equal("obd.010C");
        vm.Rows[0].ValueText.Should().Be("800", "the replay rows were not reset");
        vm.Replay.Should().BeSameAs(replay);
    }

    [Fact]
    public async Task Record_is_not_available_during_start_phase()
    {
        var clock = new ManualClock();
        StubbornChannel? slow = null;
        using var rig = LiveRig(clock, ch => slow = new StubbornChannel(ch));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        slow!.Hold = true;
        var start = vm.StartCommand.ExecuteAsync(null);
        await Eventually(() => slow.Waiting, "the start phase is waiting for the car");
        vm.IsRunning.Should().BeTrue();
        vm.ToggleRecordCommand.CanExecute(null).Should().BeFalse("there is nothing to record before polling begins");

        slow.Release();
        await start;
        vm.ToggleRecordCommand.CanExecute(null).Should().BeTrue(vm.StatusText);

        await vm.StopCommand.ExecuteAsync(null);
        vm.ToggleRecordCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Start_while_running_does_nothing()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeTrue();

        await vm.StartCommand.ExecuteAsync(null); // the button is disabled, but a direct call must be harmless

        vm.IsRunning.Should().BeTrue();
        await vm.StopCommand.ExecuteAsync(null);
        rig.Connection.IsOperationRunning.Should().BeFalse();
    }

    // ---- naming recordings -------------------------------------------------------------------------------

    private static async Task<string> RecordAndStopAsync(Rig rig, ManualClock clock)
    {
        var vm = rig.LiveData;
        await vm.StartCommand.ExecuteAsync(null);
        vm.IsRunning.Should().BeTrue(vm.StatusText);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue(vm.StatusText);
        await Task.Delay(100);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeFalse();
        await vm.StopCommand.ExecuteAsync(null);
        return rig.RecordingsFolder;
    }

    private static string[] Files(string folder) =>
        Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;

    [Theory]
    [InlineData("Basics", "C4 Picasso – Basics")]
    [InlineData("DPF", "C4 Picasso – DPF check")]
    public async Task Stop_asks_name_with_preset_suggestion(string preset, string expected)
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync(preset);

        var folder = await RecordAndStopAsync(rig, clock);

        rig.NameSuggestions.Should().Equal(expected);
        Files(folder).Should().Equal(expected + ".psalive");
        var rec = LiveRecording.Read(Path.Combine(folder, expected + ".psalive"));
        rec.Name.Should().Be(expected);
        rec.Samples.Should().NotBeEmpty();
        rig.LiveData.StatusText.Should().Be("Stopped");
    }

    [Fact]
    public async Task Typed_name_is_stored_and_used_for_the_file()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        rig.NameAnswer = _ => "  Cold start: 5/12?  ";
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");

        var folder = await RecordAndStopAsync(rig, clock);

        Files(folder).Should().Equal("Cold start 512.psalive");
        LiveRecording.Read(Path.Combine(folder, "Cold start 512.psalive")).Name.Should().Be("Cold start: 5/12?");
    }

    [Fact]
    public async Task Custom_pick_suggestion_uses_first_reading_plus_count()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        rig.LiveData.AddReadings(new[] { "obd.010C", "obd.0105", "obd.010B" });
        rig.LiveData.SuggestedRecordingName.Should().Be("C4 Picasso – Engine speed + 2 more");

        await RecordAndStopAsync(rig, clock);
        rig.NameSuggestions.Should().Equal("C4 Picasso – Engine speed + 2 more");

        // one reading: no "+ 0 more"
        using var rig2 = LiveRig(new ManualClock());
        await ConnectAsync(rig2);
        rig2.LiveData.AddReadings(new[] { "obd.010C" });
        rig2.LiveData.SuggestedRecordingName.Should().Be("C4 Picasso – Engine speed");
    }

    [Fact]
    public async Task Preset_then_any_add_or_remove_is_a_custom_pick()
    {
        using var rig = LiveRig(new ManualClock());
        await ConnectAsync(rig);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        vm.SuggestedRecordingName.Should().Be("C4 Picasso – Basics");

        vm.RemoveRowCommand.Execute(Row(vm, "obd.0123"));
        vm.SuggestedRecordingName.Should().Be("C4 Picasso – Engine speed + 5 more");

        await vm.ApplyPresetCommand.ExecuteAsync("Basics"); // puts it back: the preset is applied last and unchanged
        vm.SuggestedRecordingName.Should().Be("C4 Picasso – Basics");

        vm.AddReadings(new[] { "obd.0111" });
        vm.SuggestedRecordingName.Should().Be("C4 Picasso – Engine speed + 7 more");

        // the preset applied last, on top of other rows, is not "unchanged"
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        vm.SuggestedRecordingName.Should().Be("C4 Picasso – Engine speed + 7 more");
    }

    [Fact]
    public async Task Cancel_keeps_suggested_name()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        rig.NameAnswer = _ => null;
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");

        var folder = await RecordAndStopAsync(rig, clock);

        Files(folder).Should().Equal("C4 Picasso – Basics.psalive");
        LiveRecording.Read(Path.Combine(folder, "C4 Picasso – Basics.psalive")).Name.Should().Be("C4 Picasso – Basics");
    }

    [Fact]
    public async Task Blank_name_keeps_suggested_name()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        rig.NameAnswer = _ => "   ";
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");

        var folder = await RecordAndStopAsync(rig, clock);

        Files(folder).Should().Equal("C4 Picasso – Basics.psalive");
    }

    [Fact]
    public async Task Rename_clash_adds_number()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");

        await RecordAndStopAsync(rig, clock);
        await RecordAndStopAsync(rig, clock);
        var folder = await RecordAndStopAsync(rig, clock);

        Files(folder).Should().Equal("C4 Picasso – Basics (2).psalive", "C4 Picasso – Basics (3).psalive", "C4 Picasso – Basics.psalive");
        LiveRecording.Read(Path.Combine(folder, "C4 Picasso – Basics (2).psalive")).Name.Should().Be("C4 Picasso – Basics",
            "the stored name is what was asked, the file gets the number");
    }

    [Fact]
    public async Task Rename_failure_keeps_timestamp_name_and_says_so()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");
        Directory.CreateDirectory(Path.Combine(rig.RecordingsFolder, "C4 Picasso – Basics.psalive")); // not a file, but in the way

        var vm = rig.LiveData;
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(100);
        await vm.ToggleRecordCommand.ExecuteAsync(null);

        vm.StatusText.Should().StartWith("Recording saved as psa-live-20261212-100000.psalive (couldn't rename: ");
        await vm.StopCommand.ExecuteAsync(null);
        var kept = Path.Combine(rig.RecordingsFolder, "psa-live-20261212-100000.psalive");
        File.Exists(kept).Should().BeTrue();
        LiveRecording.Read(kept).Name.Should().Be("C4 Picasso – Basics", "the name is still stored in the file");
        vm.ExportCsvCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Record_disabled_while_name_box_open()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var box = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.NameBoxGate = box.Task;
        await ConnectAsync(rig);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(100);

        var stopping = vm.ToggleRecordCommand.ExecuteAsync(null);
        await Eventually(() => rig.NameSuggestions.Count == 1, "the name box is open");
        vm.IsRecording.Should().BeFalse();
        vm.ToggleRecordCommand.CanExecute(null).Should().BeFalse("the recording is still being ended");

        box.SetResult();
        await stopping;
        vm.ToggleRecordCommand.CanExecute(null).Should().BeTrue();
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Second_record_during_name_box_is_refused()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var box = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.NameBoxGate = box.Task;
        await ConnectAsync(rig);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(100);

        // polling stops while the name box is open (the other re-entry route)
        var stopping = vm.StopCommand.ExecuteAsync(null);
        await Eventually(() => rig.NameSuggestions.Count == 1, "the name box is open");
        vm.ToggleRecordCommand.CanExecute(null).Should().BeFalse("the poller is gone");
        await vm.ToggleRecordCommand.ExecuteAsync(null); // a click that slips through must not start a writer
        vm.IsRecording.Should().BeFalse();

        box.SetResult();
        await stopping;
        Files(rig.RecordingsFolder).Should().Equal(new[] { "C4 Picasso – Basics.psalive" }, "no second file was started");
        vm.IsRecording.Should().BeFalse();
    }

    [Fact]
    public async Task Fault_path_asks_name_via_dispatch()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, openRecordingFile: _ => new DiskFullStream());
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);

        clock.Advance(TimeSpan.FromSeconds(2));

        await Eventually(() => rig.NameSuggestions.Count == 1 && !vm.IsRecording, "the fault ends the recording and asks");
        rig.NameAskedInDispatch.Should().Equal(true);
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Fault_path_runs_the_whole_stop_inside_dispatch()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, openRecordingFile: _ => new DiskFullStream());
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue();

        var changes = new List<(string Name, bool InDispatch)>();
        var watched = new[] { nameof(vm.IsRecording), nameof(vm.IsEndingRecording), nameof(vm.StatusText) };
        vm.PropertyChanged += (_, e) =>
        {
            if (watched.Contains(e.PropertyName)) lock (changes) changes.Add((e.PropertyName!, Rig.InDispatch));
        };

        var box = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.NameBoxGate = box.Task; // the name box stays open for a while, so the stop finishes after an await
        clock.Advance(TimeSpan.FromSeconds(2)); // the next flush fails on the poller / timer thread

        await Eventually(() => rig.NameSuggestions.Count == 1 && !vm.IsRecording, "the fault asks for the name");
        box.SetResult(); // answered from another thread than the one that asked
        await Eventually(() => !vm.IsEndingRecording, "the recording is closed");
        await Task.Delay(50);
        List<(string Name, bool InDispatch)> seen;
        lock (changes) seen = changes.ToList();
        seen.Select(c => c.Name).Should().Contain(new[] { nameof(vm.IsRecording), nameof(vm.IsEndingRecording) });
        seen.Should().OnlyContain(c => c.InDispatch, "bound properties change only on the UI thread: {0}",
            string.Join(", ", seen.Select(c => $"{c.Name}:{c.InDispatch}")));
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Crash_before_stop_leaves_timestamp_file_replayable()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(100);

        // "crash": look at the file while the recording is still open and nothing has been named yet
        var file = Directory.GetFiles(rig.RecordingsFolder).Should().ContainSingle().Subject;
        Path.GetFileName(file).Should().Be("psa-live-20261212-100000.psalive");
        var rec = LiveRecording.Read(file);
        rec.Name.Should().BeNull();
        rec.Header.Readings.Should().NotBeEmpty();
        rig.NameSuggestions.Should().BeEmpty("the name is asked only on Stop");

        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Stopping_polling_while_recording_also_asks_for_the_name()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        await ConnectAsync(rig);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await Task.Delay(100);

        await vm.StopCommand.ExecuteAsync(null);

        rig.NameSuggestions.Should().Equal("C4 Picasso – Basics");
        Files(rig.RecordingsFolder).Should().Equal("C4 Picasso – Basics.psalive");
    }

    [Fact]
    public async Task Ui_updates_coalesced()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        var before = rig.LiveDispatches;

        // 100 cycles, 10 ms apart = 1 s: at most one UI update per 200 ms window.
        for (var i = 0; i < 100; i++)
        {
            var t = clock.GetUtcNow();
            vm.OnCycle(new[] { new LiveSample(t, "obd.010C", new byte[] { 0, 0 }, new DecodedValue("obd.010C", ValueStatus.Ok, i, null, "rpm")) });
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        var updates = rig.LiveDispatches - before;
        updates.Should().BeInRange(1, 6);
        var rpm = Row(vm, "obd.010C");
        rpm.Min.Should().Be(0, "min/max include the values that were never shown");
        rpm.History.Points.Count.Should().Be(updates);

        clock.Advance(TimeSpan.FromMilliseconds(200));
        vm.OnCycle(new[] { new LiveSample(clock.GetUtcNow(), "obd.010C", null, new DecodedValue("obd.010C", ValueStatus.Ok, 100, null, "rpm")) });
        rpm.ValueText.Should().Be("100");
        rpm.Max.Should().Be(100);

        // A subscriber exception never escapes to the poller.
        var act = () => vm.OnCycle(null!);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task Unsupported_pid_removed_with_note()
    {
        var clock = new ManualClock();
        PidMaskChannel? mask = null;
        using var rig = LiveRig(clock, ch => mask = new PidMaskChannel(ch, 0x10));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        await vm.StartCommand.ExecuteAsync(null);

        vm.Rows.Select(r => r.Id).Should().NotContain("obd.0110");
        vm.Rows.Should().HaveCount(Basics.Length - 1);
        vm.StatusText.Should().Contain("Not supported by this car: Mass air flow rate");
        await vm.StopCommand.ExecuteAsync(null);

        List<string> sent;
        lock (mask!.Sent) sent = mask.Sent.ToList();
        sent.Should().Contain(new[] { "7E0:0100", "7E0:0120", "7E0:0140" });
        sent.Should().NotContain("7E0:0160", "the 01 40 bitmap says nothing follows");
        sent.Should().NotContain("7E0:0110", "an unsupported PID is never polled");
        sent.Count(s => s == "7E0:0100").Should().Be(1);

        // Once per connection: a second start does not ask again.
        await vm.StartCommand.ExecuteAsync(null);
        await vm.StopCommand.ExecuteAsync(null);
        lock (mask.Sent) mask.Sent.Count(s => s == "7E0:0100").Should().Be(1);
    }

    [Fact]
    public async Task Engine_silent_on_standard_readings_keeps_them_as_no_answer()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, ch => new PidMaskChannel(ch) { ObdSilent = true });
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.ApplyPresetCommand.ExecuteAsync("DPF");

        await vm.StartCommand.ExecuteAsync(null);

        vm.Rows.Select(r => r.Id).Should().StartWith(Basics, "a support check without an answer removes nothing");
        vm.StatusText.Should().Contain("Engine did not answer standard readings");
        vm.IsRunning.Should().BeTrue("the PSA readings are still polled");
        clock.Advance(TimeSpan.FromSeconds(2));
        await Eventually(() => Row(vm, "obd.010C").ValueText == "no answer", "the silent standard readings say so");
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Standard_readings_work_when_the_engine_answers_on_the_next_start()
    {
        var clock = new ManualClock();
        PidMaskChannel? mask = null;
        using var rig = LiveRig(clock, ch => mask = new PidMaskChannel(ch) { ObdSilent = true });
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        await vm.StartCommand.ExecuteAsync(null);
        vm.StatusText.Should().Contain("Engine did not answer standard readings");
        await vm.StopCommand.ExecuteAsync(null);

        mask!.ObdSilent = false; // the ignition is on now
        await vm.StartCommand.ExecuteAsync(null);

        vm.Rows.Select(r => r.Id).Should().Equal(Basics);
        vm.StatusText.Should().Be("Reading live data");
        clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually(() => Row(vm, "obd.010C").Status == ValueStatus.Ok, "Basics rows update");
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Rail_pressure_preset_uses_first_supported_pid()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, ch => new PidMaskChannel(ch, 0x23));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");

        await vm.StartCommand.ExecuteAsync(null);

        vm.Rows.Select(r => r.Id).Should().Equal("obd.010C", "obd.0105", "obd.010B", "obd.0110", "obd.0104", "obd.0142", "obd.0122");
        vm.StatusText.Should().NotContain("Not supported");
        await vm.StopCommand.ExecuteAsync(null);

        // Support is known now: applying the Injectors preset picks 0x22 straight away.
        await vm.ApplyPresetCommand.ExecuteAsync("Injectors");
        vm.Rows.Count(r => r.Id == "obd.0122").Should().Be(1);
        vm.Rows.Should().NotContain(r => r.Id == "obd.0123");
    }

    [Fact]
    public async Task Rail_pressure_falls_back_to_absolute_pid()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, ch => new PidMaskChannel(ch, 0x23, 0x22));
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        vm.Rows.Last().Id.Should().Be("obd.0159");
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Leaving_page_stops_polling()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var shell = new ShellViewModel(rig.Connection, rig.Faults, rig.LogVm, new DocsViewModel(rig.Connection), rig.LiveData);
        shell.NavItems.Single(n => n.Title == "Live data").IsEnabled.Should().BeTrue();
        shell.SelectedNav = shell.NavItems.Single(n => n.Title == "Live data");
        await ConnectAsync(rig);
        await rig.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");
        await rig.LiveData.StartCommand.ExecuteAsync(null);
        rig.LiveData.IsRunning.Should().BeTrue();

        shell.SelectedNav = shell.NavItems.Single(n => n.Title == "Log");

        await Eventually(() => !rig.LiveData.IsRunning, "leaving the page stops polling");
        await Eventually(() => !rig.Connection.IsOperationRunning, "the connection is free again");
    }

    [Fact]
    public async Task Recording_fault_stops_recording_with_message()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock, openRecordingFile: _ => new DiskFullStream());
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue(vm.StatusText);

        clock.Advance(TimeSpan.FromSeconds(2)); // the next cycle flushes, and the disk is full

        await Eventually(() => !vm.IsRecording && !vm.IsEndingRecording, "a write failure stops the recording");
        vm.StatusText.Should().Be("Recording stopped: disk full");
        vm.IsRunning.Should().BeTrue("polling carries on");
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Recording_fault_is_never_dispatched_while_holding_the_record_gate()
    {
        // The app's dispatch is a synchronous Dispatcher.UIThread.Invoke: dispatching while the poller holds the record
        // gate would deadlock with the UI thread waiting for the gate (StartAutoRecording).
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        LiveDataViewModel? vm = null;
        var dispatchedUnderGate = 0;
        vm = new LiveDataViewModel(rig.Connection, Rig.LiveCatalog, rig.Settings,
            LivePresets.Load(Path.Combine(Rig.B78Folder, "live-presets.json")), EcuSupplierMap.Load(Rig.B78Folder),
            rig.RecordingsFolder, rig.Saver, () => Task.FromResult<string?>(null), n => Task.FromResult<string?>(n),
            a => { if (vm is not null && Monitor.IsEntered(vm.RecordGate)) Interlocked.Increment(ref dispatchedUnderGate); a(); },
            clock, _ => new DiskFullStream());
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue(vm.StatusText);

        clock.Advance(TimeSpan.FromSeconds(2)); // the next cycle's Add flushes inside the gate, and the disk is full

        await Eventually(() => !vm.IsRecording && !vm.IsEndingRecording, "a write failure stops the recording");
        vm.StatusText.Should().Be("Recording stopped: disk full");
        dispatchedUnderGate.Should().Be(0);
        await vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task Shutting_down_while_recording_uses_the_suggested_name_without_asking()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        await vm.ApplyPresetCommand.ExecuteAsync("Basics");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.IsRecording.Should().BeTrue(vm.StatusText);

        vm.BeginShutdown();
        await rig.Connection.CloseConnectionAsync();

        vm.IsRunning.Should().BeFalse();
        vm.IsEndingRecording.Should().BeFalse();
        rig.NameSuggestions.Should().BeEmpty("no name box while the app closes");
        Directory.GetFiles(rig.RecordingsFolder).Select(Path.GetFileName).Should().Equal("C4 Picasso – Basics.psalive");
    }

    [Fact]
    public async Task Add_readings_lists_modules_and_adds_selected()
    {
        var clock = new ManualClock();
        using var rig = LiveRig(clock);
        var vm = rig.LiveData;
        await ConnectAsync(rig);
        vm.ChooseModelCommand.Execute(Edc);

        var dialog = vm.CreateAddReadings();
        dialog.Modules.Select(m => m.Id).Should().StartWith("engine");
        var engine = dialog.Modules[0];
        engine.Readings[0].Id.Should().StartWith("obd.", "standard readings come first under the engine");
        dialog.SelectedModule = engine;
        dialog.SearchText = "soot";
        dialog.VisibleReadings.Should().NotBeEmpty().And.OnlyContain(r => r.Name.Contains("soot", StringComparison.OrdinalIgnoreCase));
        dialog.VisibleReadings[0].IsSelected = true;

        vm.AddReadings(dialog.SelectedIds);
        vm.Rows.Should().ContainSingle().Which.Id.Should().Be(dialog.VisibleReadings[0].Id);
    }
}
