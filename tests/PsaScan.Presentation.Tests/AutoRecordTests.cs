using FluentAssertions;
using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Presentation.LiveData;
using PsaScan.Presentation.Settings;
using ManualClock = PsaScan.Presentation.Tests.LiveDataViewModelTests.ManualClock;

namespace PsaScan.Presentation.Tests;

/// <summary>Auto-record on engine fault (spec 6.7): trigger rules, the 60 s ring buffer and the view-model flow.</summary>
public class AutoRecordTests
{
    private const string Banner = "Engine fault detected – recording started (includes the last minute)";

    // ---- trigger rules ------------------------------------------------------------------------------------

    [Fact]
    public void Engine_light_off_to_on_triggers_once()
    {
        var t = new FaultTrigger();
        t.Offer(false, 0).Should().BeNull("the first reading is the baseline");
        t.Offer(false, 0).Should().BeNull();
        t.Offer(true, 0).Should().Be("Engine light on");
        t.Offer(true, 0).Should().BeNull("still on is not a new event");
        t.Offer(false, 0).Should().BeNull();
        t.Offer(true, 0).Should().Be("Engine light on", "off then on again is a new event");
    }

    [Fact]
    public void Engine_light_already_on_at_start_does_not_trigger()
    {
        var t = new FaultTrigger();
        t.Offer(true, 1).Should().BeNull();
        t.Offer(true, 1).Should().BeNull();
    }

    [Fact]
    public void Code_count_triggers_only_above_the_highest_seen_since_start()
    {
        var t = new FaultTrigger();
        t.Offer(false, 1).Should().BeNull();
        t.Offer(false, 2).Should().Be("New engine fault (codes 1 → 2)");
        t.Offer(false, 2).Should().BeNull("2 → 2 is nothing new");
        t.Offer(false, 1).Should().BeNull("a code cleared");
        t.Offer(false, 2).Should().BeNull("2 → 1 → 2 is not above the highest seen (2)");
        t.Offer(false, 3).Should().Be("New engine fault (codes 2 → 3)");
    }

    [Fact]
    public void Light_and_count_together_give_one_note()
    {
        var t = new FaultTrigger();
        t.Offer(false, 0);
        t.Offer(true, 1).Should().Be("Engine light on, new engine fault (codes 0 → 1)");
    }

    // ---- ring buffer --------------------------------------------------------------------------------------

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<LiveSample> Cycle(DateTimeOffset t) =>
        new[] { new LiveSample(t, "obd.010C", new byte[] { 1, 2 }, new DecodedValue("obd.010C", ValueStatus.Ok, 1, null, "rpm")) };

    [Fact]
    public void Ring_keeps_only_the_last_60_s_in_time_order()
    {
        var ring = new LiveCycleRing();
        for (var s = 0; s <= 100; s++) ring.Add(Cycle(T0.AddSeconds(s)), T0.AddSeconds(s));

        var kept = ring.Snapshot(T0.AddSeconds(100));
        kept.Select(c => c[0].Time).Should().Equal(Enumerable.Range(40, 61).Select(s => T0.AddSeconds(s)));
        ring.Snapshot(T0.AddSeconds(130)).Should().HaveCount(31, "the snapshot also drops what has aged out");
        ring.Clear();
        ring.Count.Should().Be(0);
    }

    [Fact]
    public void Ring_memory_is_bounded_over_10_minutes_at_a_high_rate()
    {
        var ring = new LiveCycleRing();
        const int perSecond = 200;
        var max = 0;
        for (var i = 0; i < 600 * perSecond; i++)
        {
            var t = T0 + TimeSpan.FromSeconds((double)i / perSecond);
            ring.Add(Cycle(t), t);
            max = Math.Max(max, ring.Count);
        }
        max.Should().BeLessOrEqualTo(60 * perSecond + 1, "only ~60 s of cycles are ever held");
        ring.Count.Should().BeInRange(60 * perSecond - 1, 60 * perSecond + 1);
    }

    // ---- view-model ---------------------------------------------------------------------------------------

    /// <summary>Slows live requests a little (real time) so the poller does not spin, logs them, can hide PIDs.</summary>
    private sealed class SlowChannel : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        private readonly HashSet<int> _hidden;
        public List<string> Sent { get; } = new();
        public SlowChannel(IDiagnosticChannel inner, params int[] hidden) => (_inner, _hidden) = (inner, hidden.ToHashSet());
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public int Count(string s) { lock (Sent) return Sent.Count(x => x == s); }

        public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            lock (Sent) Sent.Add($"{requestId:X3}:{Convert.ToHexString(request)}");
            if (request is [0x01 or 0x21, _] or [0x22, _, _]) await Task.Delay(2, ct);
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

    private sealed class Setup : IDisposable
    {
        public ManualClock Clock { get; } = new();
        public Rig Rig { get; }
        public LiveSimulatorChannel? Sim;
        public SlowChannel? Ch;
        public LiveDataViewModel Vm => Rig.LiveData;

        public Setup(params int[] hidden)
        {
            Rig = new Rig(realDatabase: true, live: true, clock: Clock, wrap: ch =>
            {
                Sim = (LiveSimulatorChannel)ch;
                return Ch = new SlowChannel(ch, hidden);
            });
        }

        public async Task ConnectAsync(bool autoRecord = true, string preset = "Basics")
        {
            Rig.Connection.AdapterKind = AdapterKind.Simulator;
            await Rig.Connection.ConnectCommand.ExecuteAsync(null);
            Rig.Connection.IsConnected.Should().BeTrue(Rig.Connection.Status);
            Vm.AutoRecordOnFault = autoRecord;
            await Vm.ApplyPresetCommand.ExecuteAsync(preset);
        }

        public int StatusReads => Ch!.Count("7E0:0101");

        /// <summary>
        /// Waits until the first 01 01 was answered and its cycle handled (the baseline): 01 01 is last in the plan,
        /// so the next cycle's first request means the previous cycle is done.
        /// </summary>
        public async Task FirstStatusAsync()
        {
            await Eventually(() => StatusReads == 1, "01 01 is read at the start");
            var rpm = Ch!.Count("7E0:010C");
            await Eventually(() => Ch.Count("7E0:010C") > rpm, "the cycle with 01 01 is done");
        }

        /// <summary>
        /// Moves the clock and waits until a few table cycles followed (and, for a step of 3 s or more, which makes
        /// 01 01 due, until it was read again).
        /// </summary>
        public async Task AdvanceAsync(TimeSpan by)
        {
            var before = StatusReads;
            var rpm = Ch!.Count("7E0:010C");
            Clock.Advance(by);
            var due = by >= EngineFaultStatus.Interval;
            await Eventually(() => (!due || StatusReads > before) && Ch.Count("7E0:010C") >= rpm + 3, "the poller keeps reading");
        }

        public void Dispose() => Rig.Dispose();
    }

    private static async Task Eventually(Func<bool> condition, string because, int ms = 5000)
    {
        for (var waited = 0; waited < ms && !condition(); waited += 10) await Task.Delay(10);
        condition().Should().BeTrue(because);
    }

    [Fact]
    public async Task Engine_light_starts_a_recording_with_the_last_minute_first_and_a_marker()
    {
        using var s = new Setup();
        await s.ConnectAsync();
        var start = s.Clock.GetUtcNow();
        await s.Vm.StartCommand.ExecuteAsync(null);
        s.Vm.IsPolling.Should().BeTrue(s.Vm.StatusText);
        await s.FirstStatusAsync();
        for (var i = 0; i < 9; i++) await s.AdvanceAsync(TimeSpan.FromSeconds(10)); // cycles at 0, 10, … 90 s
        s.Vm.IsRecording.Should().BeFalse("nothing has happened yet");
        s.StatusReads.Should().Be(10, "01 01 is read once per 3 s of the clock, not every cycle");

        s.Sim!.EngineLight = true;
        var trigger = start.AddSeconds(93);
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Eventually(() => s.Vm.IsRecording, "the engine light starts a recording");
        s.Vm.FaultBanner.Should().Be(Banner);
        s.Vm.DismissFaultBannerCommand.Execute(null);
        s.Vm.FaultBanner.Should().BeNull();

        await s.AdvanceAsync(TimeSpan.FromSeconds(1));
        await s.Vm.ToggleRecordCommand.ExecuteAsync(null); // Alan presses Stop on the recording
        await s.Vm.StopCommand.ExecuteAsync(null);

        s.Rig.NameSuggestions.Should().Equal("C4 Picasso – Auto: engine fault");
        var file = Directory.GetFiles(s.Rig.RecordingsFolder).Should().ContainSingle().Subject;
        Path.GetFileName(file).Should().Be("C4 Picasso – Auto engine fault.psalive", "the colon cannot be in a file name");
        var rec = LiveRecording.Read(file);
        rec.Markers.Should().ContainSingle().Which.Should().Be(new Marker(trigger, "Engine light on"));
        var times = rec.Samples.Select(x => x.Time).Distinct().ToList();
        times.Should().BeInAscendingOrder();
        times[0].Should().Be(start.AddSeconds(40), "the last 60 s before the trigger (cycles at 40 … 90 s) come first");
        times.Should().Contain(new[] { start.AddSeconds(90), trigger, start.AddSeconds(94) });
        rec.Header.Start.Should().Be(times[0]);
        rec.Samples.Should().NotContain(x => x.ReadingId == EngineFaultStatus.ReadingId, "01 01 is not recorded");
        rec.Header.Readings.Select(r => r.Id).Should().NotContain(EngineFaultStatus.ReadingId);
        s.Vm.Rows.Select(r => r.Id).Should().NotContain(EngineFaultStatus.ReadingId, "01 01 is not a table row");
    }

    [Fact]
    public async Task New_stored_code_triggers_with_the_counts_in_the_note()
    {
        using var s = new Setup();
        await s.ConnectAsync();
        s.Sim!.StoredEngineCodes = 1;
        await s.Vm.StartCommand.ExecuteAsync(null);
        await s.FirstStatusAsync();
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        s.Vm.IsRecording.Should().BeFalse("the first reading is the baseline");

        s.Sim.StoredEngineCodes = 2;
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Eventually(() => s.Vm.IsRecording, "a new stored code starts a recording");
        await s.Vm.StopCommand.ExecuteAsync(null);

        var rec = LiveRecording.Read(Directory.GetFiles(s.Rig.RecordingsFolder).Single());
        rec.Markers.Should().ContainSingle().Which.Note.Should().Be("New engine fault (codes 1 → 2)");
    }

    [Fact]
    public async Task Already_recording_only_adds_a_marker()
    {
        using var s = new Setup();
        await s.ConnectAsync();
        await s.Vm.StartCommand.ExecuteAsync(null);
        await s.FirstStatusAsync();
        await s.Vm.ToggleRecordCommand.ExecuteAsync(null);
        s.Vm.IsRecording.Should().BeTrue(s.Vm.StatusText);

        s.Sim!.EngineLight = true;
        var trigger = s.Clock.GetUtcNow().AddSeconds(3);
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Eventually(() => s.Vm.FaultBanner is not null, "the fault is announced");
        s.Vm.IsRecording.Should().BeTrue();
        await s.Vm.StopCommand.ExecuteAsync(null);

        s.Rig.NameSuggestions.Should().Equal("C4 Picasso – Basics");
        var rec = LiveRecording.Read(Directory.GetFiles(s.Rig.RecordingsFolder).Should().ContainSingle().Subject);
        rec.Markers.Should().ContainSingle().Which.Should().Be(new Marker(trigger, "Engine light on"));
    }

    [Fact]
    public async Task Later_triggers_during_an_auto_recording_add_markers()
    {
        using var s = new Setup();
        await s.ConnectAsync();
        await s.Vm.StartCommand.ExecuteAsync(null);
        await s.FirstStatusAsync();
        s.Sim!.EngineLight = true;
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Eventually(() => s.Vm.IsRecording, "the engine light starts a recording");
        s.Sim.StoredEngineCodes = 1;
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await s.AdvanceAsync(TimeSpan.FromSeconds(1));
        await s.Vm.StopCommand.ExecuteAsync(null);

        Directory.GetFiles(s.Rig.RecordingsFolder).Should().ContainSingle();
        var rec = LiveRecording.Read(Directory.GetFiles(s.Rig.RecordingsFolder).Single());
        rec.Markers.Select(m => m.Note).Should().Equal("Engine light on", "New engine fault (codes 0 → 1)");
        s.Rig.NameSuggestions.Should().Equal("C4 Picasso – Auto: engine fault");
    }

    [Fact]
    public async Task Trigger_while_the_name_box_is_open_starts_once_it_closes()
    {
        using var s = new Setup();
        await s.ConnectAsync();
        await s.Vm.StartCommand.ExecuteAsync(null);
        await s.FirstStatusAsync();
        await s.Vm.ToggleRecordCommand.ExecuteAsync(null);
        var gate = new TaskCompletionSource<bool>();
        s.Rig.NameBoxGate = gate.Task;
        var ending = s.Vm.ToggleRecordCommand.ExecuteAsync(null);
        s.Vm.IsEndingRecording.Should().BeTrue();

        s.Sim!.EngineLight = true;
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);
        s.Vm.IsRecording.Should().BeFalse("the first recording is still being named");
        gate.SetResult(true);
        await ending;
        await Eventually(() => s.Vm.IsRecording, "the auto-recording starts once the name box is done");
        s.Vm.FaultBanner.Should().Be(Banner);
        await s.Vm.StopCommand.ExecuteAsync(null);
        Directory.GetFiles(s.Rig.RecordingsFolder).Should().HaveCount(2);
    }

    [Fact]
    public async Task Toggle_on_mid_run_starts_watching_without_losing_recording()
    {
        using var s = new Setup();
        await s.ConnectAsync(autoRecord: false);
        var start = s.Clock.GetUtcNow();
        await s.Vm.StartCommand.ExecuteAsync(null);
        await s.Vm.ToggleRecordCommand.ExecuteAsync(null);
        s.Vm.IsRecording.Should().BeTrue(s.Vm.StatusText);
        await Eventually(() => s.Ch!.Count("7E0:010C") > 3, "cycles at 0 s are recorded");
        await s.AdvanceAsync(TimeSpan.FromSeconds(1)); // and at 1 s
        await Eventually(() => s.Vm.Rows[0].History.Points.Count > 0, "graph history fills");
        var rpm = s.Vm.Rows.Single(r => r.Id == "obd.010C");
        var firstPoint = rpm.History.Points[0].Time;
        s.StatusReads.Should().Be(0);

        s.Sim!.EngineLight = true; // already on when watching starts: the new baseline, no trigger from it
        s.Vm.AutoRecordOnFault = true;
        await s.FirstStatusAsync();
        s.Vm.StatusText.Should().Be("Auto-record on: watching the engine light.");
        s.Vm.IsPolling.Should().BeTrue();
        s.Vm.IsRecording.Should().BeTrue("the recording carries on through the restart");
        s.Vm.FaultBanner.Should().BeNull("the first 01 01 answer after turning it on is the baseline");
        rpm.History.Points[0].Time.Should().Be(firstPoint, "graph history is kept");
        s.Vm.Rows.Should().Contain(r => r.Id == "obd.010C").Which.Should().BeSameAs(rpm);

        s.Sim.EngineLight = false;
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        s.Sim.EngineLight = true;
        var trigger = s.Clock.GetUtcNow().AddSeconds(3);
        await s.AdvanceAsync(TimeSpan.FromSeconds(3));
        await Eventually(() => s.Vm.FaultBanner is not null, "the light coming on is seen");
        await s.Vm.StopCommand.ExecuteAsync(null);

        s.Rig.NameSuggestions.Should().Equal("C4 Picasso – Basics");
        var rec = LiveRecording.Read(Directory.GetFiles(s.Rig.RecordingsFolder).Should().ContainSingle().Subject);
        rec.Markers.Should().ContainSingle().Which.Should().Be(new Marker(trigger, "Engine light on"));
        var times = rec.Samples.Select(x => x.Time).Distinct().ToList();
        times.Should().BeInAscendingOrder();
        times.Should().Contain(new[] { start, start.AddSeconds(1), trigger }, "one recording from before and after the restart");
        rec.Samples.Should().NotContain(x => x.ReadingId == EngineFaultStatus.ReadingId);
    }

    [Fact]
    public async Task Toggle_on_mid_run_runs_the_support_check_when_it_was_never_done()
    {
        using var s = new Setup();
        await s.ConnectAsync(autoRecord: false, preset: "DPF");
        await s.Vm.StartCommand.ExecuteAsync(null);
        await Eventually(() => s.Ch!.Count("752:21CB") + s.Ch.Count("752:21C9") > 3 || s.Ch.Sent.Count > 20, "polling");
        s.Ch!.Count("7E0:0100").Should().Be(0, "no standard readings and auto-record off: no support check yet");

        s.Vm.AutoRecordOnFault = true;
        await Eventually(() => s.StatusReads == 1, "01 01 is read after the support check");
        s.Ch.Count("7E0:0100").Should().Be(1);
        s.Vm.IsPolling.Should().BeTrue();
        await s.Vm.StopCommand.ExecuteAsync(null);
        s.Vm.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Toggle_off_sends_no_01_01_and_never_records()
    {
        using var s = new Setup();
        await s.ConnectAsync(autoRecord: false);
        s.Sim!.EngineLight = true;
        await s.Vm.StartCommand.ExecuteAsync(null);
        await Eventually(() => s.Ch!.Count("7E0:010C") > 3, "polling");
        s.Clock.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        await s.Vm.StopCommand.ExecuteAsync(null);
        s.StatusReads.Should().Be(0);
        s.Vm.IsRecording.Should().BeFalse();
        Directory.Exists(s.Rig.RecordingsFolder).Should().BeFalse();
    }

    [Fact]
    public async Task Toggle_disabled_with_the_reason_when_01_01_is_unsupported()
    {
        using var s = new Setup(0x01);
        await s.ConnectAsync();
        s.Vm.IsAutoRecordAvailable.Should().BeTrue("not known before the support check");

        await s.Vm.StartCommand.ExecuteAsync(null);
        await Eventually(() => s.Ch!.Count("7E0:010C") > 3, "polling");
        s.Clock.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        await s.Vm.StopCommand.ExecuteAsync(null);

        s.Vm.IsAutoRecordAvailable.Should().BeFalse();
        s.Vm.AutoRecordToolTip.Should().Contain("does not report the engine light");
        s.StatusReads.Should().Be(0);
        s.Vm.AutoRecordOnFault.Should().BeTrue("the choice is kept for another car");
    }

    [Fact]
    public async Task Support_check_runs_for_auto_record_even_without_standard_rows()
    {
        using var s = new Setup();
        await s.ConnectAsync(preset: "DPF");
        s.Vm.Rows.Should().NotContain(r => r.Id.StartsWith("obd.", StringComparison.Ordinal));
        await s.Vm.StartCommand.ExecuteAsync(null);
        await Eventually(() => s.StatusReads == 1, "01 01 is read with PSA readings only");
        await s.Vm.StopCommand.ExecuteAsync(null);
    }

    [Fact]
    public void Setting_is_off_by_default_and_remembered()
    {
        using var rig = new Rig(realDatabase: true);
        rig.LiveData.AutoRecordOnFault.Should().BeFalse();
        rig.Settings.AutoRecordOnFault.Should().BeFalse();

        rig.LiveData.AutoRecordOnFault = true;

        rig.Settings.AutoRecordOnFault.Should().BeTrue();
        new UserSettingsStore(rig.SettingsFolder).AutoRecordOnFault.Should().BeTrue();
        rig.LiveData.AutoRecordToolTip.Should().Contain("engine light");
    }
}
