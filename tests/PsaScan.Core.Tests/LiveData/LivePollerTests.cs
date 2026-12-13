using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Protocols;
using PsaScan.Core.Transport;

namespace PsaScan.Core.Tests.LiveData;

public class LivePollerTests
{
    private const ushort Obd = 0x7E0, Engine = 0x752, Bsi = 0x765;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10); // hang guard only, never a timing assertion

    // ---------- helpers ----------

    private static ModuleDefinition Mod(string id, ushort req, ushort resp) =>
        new(id, id, ProtocolKind.Auto, req, resp, 500, false, "test", new Dictionary<string, string>());

    private static readonly VehicleProfile Vehicle = new("v", "V", new List<string>(),
        new List<ModuleDefinition> { Mod("engine", Engine, 0x652), Mod("bsi", Bsi, 0x665) });

    private static ReadingDefinition R(string id, string module, ReadingService s, ushort ident) =>
        new(id, module, null, id, "G", s, ident, 1,
            new List<ReadingParam> { new("p", "p", "1.7-1.0", ParamType.Uint, 1, 0, "u", new Dictionary<long, string>()) },
            "test", false, null);

    private static IReadOnlyList<LiveRequest> Plan(params ReadingDefinition[] readings) => LiveRequestPlan.Build(Vehicle, readings);

    /// <summary>Records every request with the cycle number it was sent in; answers positively by default.</summary>
    private sealed class FakeChannel : IDiagnosticChannel
    {
        public readonly List<(int Cycle, ushort Id, byte[] Data)> Sent = new();
        public int Cycle = 1;
        public Func<ushort, byte[], byte[]>? Respond;
        public Func<ushort, byte[], CancellationToken, Task<byte[]>>? RespondAsync;
        public Action<ushort, byte[]>? OnSend;

        public string Description => "fake";
        public bool IsOpen => true;
        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            lock (Sent) Sent.Add((Cycle, requestId, request.ToArray()));
            OnSend?.Invoke(requestId, request);
            if (RespondAsync != null) return RespondAsync(requestId, request, ct);
            try { return Task.FromResult((Respond ?? Positive)(requestId, request)); }
            catch (Exception ex) { return Task.FromException<byte[]>(ex); }
        }

        public static byte[] Positive(ushort id, byte[] req) => req[0] switch
        {
            0x10 => new byte[] { 0x50, req[1] },
            0x3E => req.Length == 1 ? new byte[] { 0x7E } : new byte[] { 0x7E, 0x00 },
            _ => req.Select((b, i) => i == 0 ? (byte)(b + 0x40) : b).Append((byte)0x10).ToArray(),
        };

        public List<(int Cycle, ushort Id, byte[] Data)> To(ushort id) => Sent.Where(s => s.Id == id).ToList();
        public static string Hex(byte[] d) => string.Join(" ", d.Select(b => b.ToString("X2")));
    }

    /// <summary>Time moves only by <see cref="Advance"/>; timers (Task.Delay) fire only when advanced past their due time.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = new();
        private DateTimeOffset _now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

        /// <summary>Released once each time a timer is created (e.g. the poller starts a back-off).</summary>
        public SemaphoreSlim TimerCreated { get; } = new(0);

        public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }

        public void Advance(TimeSpan by)
        {
            List<FakeTimer> due;
            lock (_lock)
            {
                _now += by;
                due = _timers.Where(t => t.Due <= _now).ToList();
                foreach (var t in due) _timers.Remove(t);
            }
            foreach (var t in due) t.Fire(); // outside the lock: continuations may create the next timer
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new FakeTimer(this, callback, state);
            t.Change(dueTime, period);
            TimerCreated.Release();
            return t;
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly ManualClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            public DateTimeOffset Due;

            public FakeTimer(ManualClock clock, TimerCallback callback, object? state) =>
                (_clock, _callback, _state) = (clock, callback, state);

            public void Fire() => _callback(_state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_clock._lock)
                {
                    _clock._timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = _clock._now + dueTime;
                    _clock._timers.Add(this);
                }
                return true;
            }

            public void Dispose() { lock (_clock._lock) _clock._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    /// <summary>Runs exactly <paramref name="cycles"/> cycles (cancelling from inside the cycle handler).</summary>
    private static async Task<List<IReadOnlyList<LiveSample>>> Run(
        FakeChannel ch, IReadOnlyList<LiveRequest> plan, int cycles, ManualClock? clock = null,
        Action<int>? afterCycle = null, LivePoller? poller = null)
    {
        poller ??= new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock ?? new ManualClock());
        var seen = new List<IReadOnlyList<LiveSample>>();
        using var cts = new CancellationTokenSource();
        poller.CycleCompleted += samples =>
        {
            seen.Add(samples);
            afterCycle?.Invoke(seen.Count);
            ch.Cycle = seen.Count + 1;
            if (seen.Count >= cycles) cts.Cancel();
        };
        await poller.RunAsync(plan, cts.Token).WaitAsync(Guard);
        return seen;
    }

    private static List<string> ReadsOnly(IEnumerable<(int Cycle, ushort Id, byte[] Data)> sent) =>
        sent.Where(s => s.Data[0] is 0x01 or 0x21 or 0x22).Select(s => $"{s.Id:X3}:{FakeChannel.Hex(s.Data)}").ToList();

    // ---------- tests ----------

    [Fact]
    public async Task Sends_each_request_once_per_cycle()
    {
        var plan = Plan(
            R("rpm", "engine", ReadingService.Obd01, 0x0C),
            R("lid", "engine", ReadingService.Kwp21, 0xCB),
            R("did1", "bsi", ReadingService.Uds22, 0x1234),
            R("did1b", "bsi", ReadingService.Uds22, 0x1234),
            R("did2", "bsi", ReadingService.Uds22, 0x1235));
        var ch = new FakeChannel();

        var cycles = await Run(ch, plan, 3);

        cycles.Should().HaveCount(3);
        for (var c = 1; c <= 3; c++)
            ReadsOnly(ch.Sent.Where(s => s.Cycle == c)).Should().Equal(
                "7E0:01 0C", "752:21 CB", "765:22 12 34", "765:22 12 35");
        foreach (var cycle in cycles)
        {
            cycle.Select(s => s.ReadingId).Should().Equal("rpm", "lid", "did1", "did1b", "did2");
            cycle.Should().OnlyContain(s => s.Value.Status == ValueStatus.Ok && s.Value.Number == 0x10);
            cycle.Should().OnlyContain(s => s.Raw != null && s.Raw.SequenceEqual(new byte[] { 0x10 }));
        }
    }

    [Fact]
    public async Task Opens_kwp_session_before_21_and_uds_session_before_22()
    {
        var plan = Plan(
            R("rpm", "engine", ReadingService.Obd01, 0x0C),
            R("a", "engine", ReadingService.Kwp21, 0xC9),
            R("b", "engine", ReadingService.Kwp21, 0xCB),
            R("d", "bsi", ReadingService.Uds22, 0x1234));
        var ch = new FakeChannel();

        await Run(ch, plan, 2);

        ch.Sent.Select(s => $"{s.Cycle}/{s.Id:X3}:{FakeChannel.Hex(s.Data)}").Should().Equal(
            "1/7E0:01 0C", "1/752:10 C0", "1/752:21 C9", "1/752:21 CB", "1/765:10 03", "1/765:22 12 34",
            "2/7E0:01 0C", "2/752:21 C9", "2/752:21 CB", "2/765:22 12 34");
    }

    [Fact]
    public async Task Never_sends_21_while_uds_session_open_without_reopening()
    {
        // One module with both a KWP local id and a UDS DID: the session must switch every time.
        var plan = Plan(
            R("k", "engine", ReadingService.Kwp21, 0xC9),
            R("u", "engine", ReadingService.Uds22, 0x1234));
        var ch = new FakeChannel();

        var cycles = await Run(ch, plan, 3);

        ch.To(Engine).Select(s => FakeChannel.Hex(s.Data)).Should().Equal(
            "10 C0", "21 C9", "10 03", "22 12 34",
            "10 C0", "21 C9", "10 03", "22 12 34",
            "10 C0", "21 C9", "10 03", "22 12 34");
        AssertSessionsMatchServices(ch.Sent);
        cycles.SelectMany(c => c).Should().OnlyContain(s => s.Value.Status == ValueStatus.Ok);
    }

    private static void AssertSessionsMatchServices(IEnumerable<(int Cycle, ushort Id, byte[] Data)> sent)
    {
        var session = new Dictionary<ushort, byte>();
        foreach (var (_, id, d) in sent)
        {
            if (d[0] == 0x10) session[id] = d[1];
            if (d[0] == 0x21) session.GetValueOrDefault(id).Should().Be(0xC0, "a 21 needs the KWP session");
            if (d[0] == 0x22) session.GetValueOrDefault(id).Should().Be(0x03, "a 22 needs the UDS session");
        }
    }

    [Fact]
    public async Task Tester_present_after_2s_idle()
    {
        var plan = Plan(
            R("k", "engine", ReadingService.Kwp21, 0xC9),
            R("u", "bsi", ReadingService.Uds22, 0x1234),
            R("rpm", "engine", ReadingService.Obd01, 0x0C));
        var ch = new FakeChannel();
        var clock = new ManualClock();

        await Run(ch, plan, 4, clock, afterCycle: n =>
        {
            if (n == 1) clock.Advance(TimeSpan.FromSeconds(2));       // idle exactly 2 s → tester present
            if (n == 2) clock.Advance(TimeSpan.FromMilliseconds(1999)); // under 2 s → none
            if (n == 3) clock.Advance(TimeSpan.FromSeconds(5));       // long gap → tester present again
        });

        ch.Sent.Select(s => $"{s.Cycle}/{s.Id:X3}:{FakeChannel.Hex(s.Data)}").Should().Equal(
            "1/7E0:01 0C", "1/752:10 C0", "1/752:21 C9", "1/765:10 03", "1/765:22 12 34",
            "2/7E0:01 0C", "2/752:3E", "2/752:21 C9", "2/765:3E 00", "2/765:22 12 34",
            "3/7E0:01 0C", "3/752:21 C9", "3/765:22 12 34",
            "4/7E0:01 0C", "4/752:3E", "4/752:21 C9", "4/765:3E 00", "4/765:22 12 34");
    }

    [Fact]
    public async Task Tester_present_checked_per_module_during_a_long_cycle()
    {
        // Each request takes 0.5 s on the fake clock. Engine has five local ids, so in cycle 2 the engine
        // was spoken to 1 s ago (no tester present) but bsi's turn comes 2.5 s after it was last spoken to.
        var plan = Plan(
            R("k1", "engine", ReadingService.Kwp21, 0x01),
            R("k2", "engine", ReadingService.Kwp21, 0x02),
            R("k3", "engine", ReadingService.Kwp21, 0x03),
            R("k4", "engine", ReadingService.Kwp21, 0x04),
            R("k5", "engine", ReadingService.Kwp21, 0x05),
            R("u", "bsi", ReadingService.Uds22, 0x1234));
        var ch = new FakeChannel();
        var clock = new ManualClock();
        ch.OnSend = (_, _) => clock.Advance(TimeSpan.FromMilliseconds(500));

        await Run(ch, plan, 2, clock);

        ch.Sent.Select(s => $"{s.Cycle}/{s.Id:X3}:{FakeChannel.Hex(s.Data)}").Should().Equal(
            "1/752:10 C0", "1/752:21 01", "1/752:21 02", "1/752:21 03", "1/752:21 04", "1/752:21 05",
            "1/765:10 03", "1/765:22 12 34",
            "2/752:21 01", "2/752:21 02", "2/752:21 03", "2/752:21 04", "2/752:21 05",
            "2/765:3E 00", "2/765:22 12 34");
    }

    [Fact]
    public async Task Tester_present_failure_reopens_session()
    {
        var plan = Plan(R("k", "engine", ReadingService.Kwp21, 0xC9));
        var ch = new FakeChannel();
        var clock = new ManualClock();
        ch.Respond = (id, req) => req[0] == 0x3E ? throw new NoResponseException("NO DATA") : FakeChannel.Positive(id, req);

        var cycles = await Run(ch, plan, 2, clock, afterCycle: _ => clock.Advance(TimeSpan.FromSeconds(3)));

        ch.Sent.Select(s => FakeChannel.Hex(s.Data)).Should().Equal("10 C0", "21 C9", "3E", "10 C0", "21 C9");
        cycles[1].Single().Value.Status.Should().Be(ValueStatus.Ok);
    }

    [Fact]
    public async Task Silent_module_marked_no_answer_and_retried_every_5th_cycle_while_others_continue()
    {
        var plan = Plan(
            R("k", "engine", ReadingService.Kwp21, 0xC9),
            R("u1", "bsi", ReadingService.Uds22, 0x1234),
            R("u2", "bsi", ReadingService.Uds22, 0x1235));
        var ch = new FakeChannel();
        var bsiAlive = false;
        ch.Respond = (id, req) => id == Bsi && !bsiAlive ? throw new NoResponseException("NO DATA") : FakeChannel.Positive(id, req);

        var cycles = await Run(ch, plan, 14, afterCycle: n => { if (n == 10) bsiAlive = true; });

        // Session start fails in cycles 1-3 (3 strikes) → skipped in 4-7, retried in 8, skipped 9-12,
        // retried in 13 (now answering) and polled normally from then on.
        ch.To(Bsi).Select(s => s.Cycle).Distinct().Should().Equal(1, 2, 3, 8, 13, 14);
        ch.To(Bsi).Where(s => s.Cycle <= 8).Should().OnlyContain(s => s.Data[0] == 0x10, "no read is sent without a session");
        ch.To(Bsi).Where(s => s.Cycle >= 13).Select(s => $"{s.Cycle}:{FakeChannel.Hex(s.Data)}").Should().Equal(
            "13:10 03", "13:22 12 34", "13:22 12 35", "14:22 12 34", "14:22 12 35");

        ch.To(Engine).Where(s => s.Data[0] == 0x21).Should().HaveCount(14, "the engine keeps being read every cycle");
        for (var c = 0; c < 14; c++)
        {
            cycles[c].Select(s => s.ReadingId).Should().Equal("k", "u1", "u2");
            cycles[c][0].Value.Status.Should().Be(ValueStatus.Ok);
            var bsiStatus = c < 12 ? ValueStatus.NoAnswer : ValueStatus.Ok;
            cycles[c].Skip(1).Should().OnlyContain(s => s.Value.Status == bsiStatus);
            if (c < 12) cycles[c].Skip(1).Should().OnlyContain(s => s.Raw == null);
        }
    }

    [Fact]
    public async Task Three_timeouts_in_one_cycle_skip_rest_of_module()
    {
        var plan = Plan(
            R("a", "engine", ReadingService.Obd01, 0x05),
            R("b", "engine", ReadingService.Obd01, 0x0B),
            R("c", "engine", ReadingService.Obd01, 0x0C),
            R("d", "engine", ReadingService.Obd01, 0x0D),
            R("e", "engine", ReadingService.Obd01, 0x23),
            R("k", "engine", ReadingService.Kwp21, 0xC9));
        var ch = new FakeChannel();
        ch.Respond = (id, req) => id == Obd ? throw new AdapterException("CAN ERROR") : FakeChannel.Positive(id, req);

        var cycles = await Run(ch, plan, 1);

        ch.To(Obd).Should().HaveCount(3);
        cycles[0].Take(5).Should().OnlyContain(s => s.Value.Status == ValueStatus.NoAnswer && s.Raw == null);
        cycles[0][5].Value.Status.Should().Be(ValueStatus.Ok);
    }

    [Fact]
    public async Task Negative_or_mismatched_response_gives_no_answer_for_that_request_only()
    {
        var plan = Plan(
            R("bad", "bsi", ReadingService.Uds22, 0x1111),
            R("odd", "bsi", ReadingService.Uds22, 0x2222),
            R("bad2", "bsi", ReadingService.Uds22, 0x3333),
            R("good", "bsi", ReadingService.Uds22, 0x4444));
        var ch = new FakeChannel();
        ch.Respond = (id, req) => (req[0], req.Length > 1 ? req[1] : 0) switch
        {
            (0x22, 0x11) => new byte[] { 0x7F, 0x22, 0x31 },
            (0x22, 0x22) => new byte[] { 0x62, 0x99, 0x99, 0x10 }, // wrong DID echoed
            (0x22, 0x33) => new byte[] { 0x7F, 0x22, 0x31 },
            _ => FakeChannel.Positive(id, req),
        };

        var cycles = await Run(ch, plan, 6);

        // The module answers, so it is never skipped: every request goes out every cycle.
        ReadsOnly(ch.Sent).Should().HaveCount(24);
        foreach (var c in cycles)
        {
            c.Take(3).Should().OnlyContain(s => s.Value.Status == ValueStatus.NoAnswer && s.Raw == null);
            c[3].Value.Status.Should().Be(ValueStatus.Ok);
        }
    }

    [Fact]
    public async Task All_modules_silent_retries_every_cycle_instead_of_spinning()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C));
        var ch = new FakeChannel { Respond = (_, _) => throw new NoResponseException("NO DATA") };
        var clock = new ManualClock();
        var done = false;
        var pump = Task.Run(async () => // lets each no-answer back-off elapse on the fake clock
        {
            while (!Volatile.Read(ref done))
                if (await clock.TimerCreated.WaitAsync(50)) clock.Advance(LivePoller.NoAnswerBackOff);
        });

        await Run(ch, plan, 8, clock);
        Volatile.Write(ref done, true);
        await pump.WaitAsync(Guard);

        // Nothing else to poll, so skipping would spin through empty cycles: it is retried every cycle.
        ch.Sent.Select(s => s.Cycle).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
    }

    [Fact]
    public async Task Instant_failures_back_off_instead_of_spinning()
    {
        // A channel that fails at once (simulator with nothing recorded, a quick CAN ERROR) must not make a hot loop.
        var plan = Plan(
            R("rpm", "engine", ReadingService.Obd01, 0x0C),
            R("k", "engine", ReadingService.Kwp21, 0xC9));
        var ch = new FakeChannel { Respond = (_, _) => throw new AdapterException("CAN ERROR") };
        var clock = new ManualClock();
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);
        var cycles = 0;
        poller.CycleCompleted += _ => Interlocked.Increment(ref cycles);
        using var cts = new CancellationTokenSource();

        var run = poller.RunAsync(plan, cts.Token);
        (await clock.TimerCreated.WaitAsync(Guard)).Should().BeTrue("the poller backs off after a cycle with no answer");
        Volatile.Read(ref cycles).Should().Be(1);

        clock.Advance(TimeSpan.FromMilliseconds(249));
        Volatile.Read(ref cycles).Should().Be(1, "the back-off is 250 ms");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        (await clock.TimerCreated.WaitAsync(Guard)).Should().BeTrue();
        Volatile.Read(ref cycles).Should().Be(2);

        for (var i = 0; i < 3; i++) // the rest of one fake second
        {
            clock.Advance(LivePoller.NoAnswerBackOff);
            (await clock.TimerCreated.WaitAsync(Guard)).Should().BeTrue();
        }
        Volatile.Read(ref cycles).Should().Be(5, "at most 1 + 4 cycles per second while nothing answers");
        var sent = ch.Sent.Count;

        cts.Cancel(); // during a back-off
        await run.WaitAsync(Guard);
        Volatile.Read(ref cycles).Should().Be(5);
        ch.Sent.Count.Should().Be(sent);
    }

    [Fact]
    public async Task Disconnect_publishes_no_answer_then_throws()
    {
        var plan = Plan(
            R("rpm", "engine", ReadingService.Obd01, 0x0C),
            R("k", "engine", ReadingService.Kwp21, 0xC9),
            R("u", "bsi", ReadingService.Uds22, 0x1234));
        var ch = new FakeChannel();
        ch.Respond = (id, req) => ch.Cycle == 2 && id == Engine ? throw new AdapterDisconnectedException("unplugged") : FakeChannel.Positive(id, req);
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), new ManualClock());
        var seen = new List<IReadOnlyList<LiveSample>>();
        poller.CycleCompleted += s => { seen.Add(s); ch.Cycle = seen.Count + 1; };

        var act = () => poller.RunAsync(plan, CancellationToken.None).WaitAsync(Guard);

        await act.Should().ThrowAsync<AdapterDisconnectedException>();
        seen.Should().HaveCount(2);
        seen[0].Should().OnlyContain(s => s.Value.Status == ValueStatus.Ok);
        seen[1].Select(s => s.ReadingId).Should().Equal("rpm", "k", "u");
        seen[1].Should().OnlyContain(s => s.Value.Status == ValueStatus.NoAnswer && s.Raw == null);
        ch.Sent.Should().NotContain(s => s.Id == Bsi && s.Cycle == 2, "nothing is sent after the disconnect");
        poller.ReadingsPerSecond.Should().Be(0);
    }

    [Fact]
    public async Task Cancel_returns_promptly()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ch = new FakeChannel
        {
            RespondAsync = async (_, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Array.Empty<byte>();
            },
        };
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), new ManualClock());
        var published = 0;
        poller.CycleCompleted += _ => published++;
        using var cts = new CancellationTokenSource();

        var run = poller.RunAsync(plan, cts.Token);
        await entered.Task.WaitAsync(Guard);
        cts.Cancel();

        await run.WaitAsync(Guard); // completes without throwing
        published.Should().Be(0);
    }

    [Fact]
    public async Task Already_cancelled_token_sends_nothing()
    {
        var ch = new FakeChannel();
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), new ManualClock());

        await poller.RunAsync(Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C)), new CancellationToken(true)).WaitAsync(Guard);

        ch.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispose_stops_a_running_loop()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ch = new FakeChannel
        {
            RespondAsync = async (_, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Array.Empty<byte>();
            },
        };
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), new ManualClock());

        var run = poller.RunAsync(plan, CancellationToken.None);
        await entered.Task.WaitAsync(Guard);
        await poller.DisposeAsync().AsTask().WaitAsync(Guard);

        run.IsCompletedSuccessfully.Should().BeTrue();
        await FluentActions.Invoking(() => poller.RunAsync(plan, CancellationToken.None))
            .Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Rate_reported()
    {
        // One PID with two readings, 100 ms per request on the fake clock → 20 readings/s.
        var plan = Plan(
            R("a", "engine", ReadingService.Obd01, 0x0C),
            R("b", "engine", ReadingService.Obd01, 0x0C));
        var ch = new FakeChannel();
        var clock = new ManualClock();
        ch.OnSend = (_, _) => clock.Advance(TimeSpan.FromMilliseconds(100));
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);
        var rates = new List<double>();
        poller.CycleCompleted += _ => rates.Add(poller.ReadingsPerSecond);

        await Run(ch, plan, 30, clock, poller: poller);

        rates[0].Should().BeGreaterThan(0);
        rates[29].Should().BeApproximately(20, 0.001);
    }

    [Fact]
    public async Task Rate_counts_only_ok_readings()
    {
        var plan = Plan(
            R("a", "engine", ReadingService.Obd01, 0x0C),
            R("b", "engine", ReadingService.Obd01, 0x0D));
        var ch = new FakeChannel();
        var clock = new ManualClock();
        ch.OnSend = (_, _) => clock.Advance(TimeSpan.FromMilliseconds(100));
        ch.Respond = (id, req) => req[1] == 0x0D ? new byte[] { 0x7F, 0x01, 0x12 } : FakeChannel.Positive(id, req);
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);
        var rates = new List<double>();
        poller.CycleCompleted += _ => rates.Add(poller.ReadingsPerSecond);

        await Run(ch, plan, 30, clock, poller: poller);

        rates[29].Should().BeApproximately(5, 0.001); // 20 requests in 2 s, 10 of them Ok with 1 reading each
    }

    [Fact]
    public async Task Only_allowed_payloads_reach_channel()
    {
        var plan = Plan(
            R("rpm", "engine", ReadingService.Obd01, 0x0C),
            R("k", "engine", ReadingService.Kwp21, 0xC9),
            R("u", "engine", ReadingService.Uds22, 0x1234),
            R("u2", "bsi", ReadingService.Uds22, 0x1234));
        var ch = new FakeChannel();
        var clock = new ManualClock();
        var flaky = 0;
        ch.Respond = (id, req) => ++flaky % 4 == 0 ? throw new NoResponseException("x") : FakeChannel.Positive(id, req);

        await Run(ch, plan, 20, clock, afterCycle: n => clock.Advance(TimeSpan.FromSeconds(n % 3)));

        ch.Sent.Should().NotBeEmpty();
        ch.Sent.Should().OnlyContain(s => LiveRequestPlan.IsAllowed(s.Data));
        ch.Sent.Where(s => s.Data[0] == 0x01).Should().OnlyContain(s => s.Id == Obd);
        AssertSessionsMatchServices(ch.Sent);
    }

    [Fact]
    public async Task Plan_with_forbidden_payload_is_rejected_before_anything_is_sent()
    {
        var good = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C))[0];
        var write = good with { Payload = new byte[] { 0x2E, 0x12, 0x34 } };
        var wrongService = good with { Service = ReadingService.Kwp21, Payload = new byte[] { 0x22, 0x12, 0x34 } };
        var ch = new FakeChannel();
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), new ManualClock());

        await FluentActions.Invoking(() => poller.RunAsync(new[] { good, write }, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Invoking(() => poller.RunAsync(new[] { wrongService }, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        ch.Sent.Should().BeEmpty();
    }
    // ---------- minimum interval (auto-record's 01 01) ----------

    [Fact]
    public async Task Interval_request_is_sent_only_every_3_s_while_others_run_every_cycle()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C)).Append(EngineFaultStatus.Request("engine")).ToList();
        var ch = new FakeChannel();
        var clock = new ManualClock();

        // 1 s per cycle: 01 01 due at cycles 1, 4, 7, 10 (t = 0, 3, 6, 9 s).
        var cycles = await Run(ch, plan, 10, clock, afterCycle: _ => clock.Advance(TimeSpan.FromSeconds(1)));

        ch.Sent.Where(s => s.Data.SequenceEqual(new byte[] { 0x01, 0x0C })).Select(s => s.Cycle)
            .Should().Equal(Enumerable.Range(1, 10));
        ch.Sent.Where(s => s.Data.SequenceEqual(new byte[] { 0x01, 0x01 })).Select(s => s.Cycle)
            .Should().Equal(1, 4, 7, 10);
        // A skipped request publishes no sample at all (not a no-answer one).
        cycles.Select(c => c.Any(s => s.ReadingId == EngineFaultStatus.ReadingId))
            .Should().Equal(true, false, false, true, false, false, true, false, false, true);
    }

    [Fact]
    public async Task Interval_measured_by_the_clock_not_by_cycles()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C)).Append(EngineFaultStatus.Request("engine")).ToList();
        var ch = new FakeChannel();
        var clock = new ManualClock();

        // 2999 ms after the first: not yet; 3000 ms: due.
        await Run(ch, plan, 4, clock, afterCycle: n =>
        {
            if (n == 1) clock.Advance(TimeSpan.FromMilliseconds(2999));
            if (n == 2) clock.Advance(TimeSpan.FromMilliseconds(1));
        });

        ch.Sent.Where(s => s.Data.SequenceEqual(new byte[] { 0x01, 0x01 })).Select(s => s.Cycle).Should().Equal(1, 3);
    }

    [Fact]
    public async Task Only_interval_request_left_waits_until_due_without_back_off_or_empty_cycles()
    {
        // Nothing else in the plan: after the first 01 01, nothing is due for 3 s. The poller must neither spin nor
        // publish empty cycles, and a cycle with nothing to send is not "no positive answer" (no 250 ms back-off).
        var plan = new[] { EngineFaultStatus.Request("engine") };
        var ch = new FakeChannel();
        var clock = new ManualClock();
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);
        var cycles = new List<IReadOnlyList<LiveSample>>();
        poller.CycleCompleted += c => { lock (cycles) cycles.Add(c); };
        using var cts = new CancellationTokenSource();

        var run = poller.RunAsync(plan, cts.Token);
        (await clock.TimerCreated.WaitAsync(Guard)).Should().BeTrue("the poller waits for the next due time");
        lock (cycles) cycles.Should().HaveCount(1);
        ch.Sent.Should().HaveCount(1);

        clock.Advance(LivePoller.NoAnswerBackOff);
        ch.Sent.Should().HaveCount(1, "the wait is until 01 01 is due, not a 250 ms back-off");
        clock.Advance(TimeSpan.FromSeconds(3) - LivePoller.NoAnswerBackOff);
        (await clock.TimerCreated.WaitAsync(Guard)).Should().BeTrue();
        ch.Sent.Should().HaveCount(2);
        lock (cycles)
        {
            cycles.Should().HaveCount(2);
            cycles.Should().OnlyContain(c => c.Count == 1 && c[0].Value.Status == ValueStatus.Ok);
        }

        cts.Cancel();
        await run.WaitAsync(Guard);
    }

    [Fact]
    public async Task Skipped_interval_request_does_not_cause_back_off_when_others_answer()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C)).Append(EngineFaultStatus.Request("engine")).ToList();
        var ch = new FakeChannel();
        var clock = new ManualClock();
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);

        await Run(ch, plan, 20, clock, poller: poller);

        clock.TimerCreated.CurrentCount.Should().Be(0, "every cycle had a positive answer: no back-off, no wait");
        ch.Sent.Count(s => s.Data[1] == 0x01).Should().Be(1, "the clock never moved");
    }

    [Fact]
    public async Task Interval_request_with_no_answer_still_waits_its_interval_and_others_back_off_normally()
    {
        var plan = Plan(R("rpm", "engine", ReadingService.Obd01, 0x0C)).Append(EngineFaultStatus.Request("engine")).ToList();
        var ch = new FakeChannel { Respond = (id, req) => req[1] == 0x01 ? throw new NoResponseException("x") : FakeChannel.Positive(id, req) };
        var clock = new ManualClock();

        await Run(ch, plan, 6, clock, afterCycle: _ => clock.Advance(TimeSpan.FromSeconds(1)));

        ch.Sent.Where(s => s.Data.SequenceEqual(new byte[] { 0x01, 0x01 })).Select(s => s.Cycle).Should().Equal(1, 4);
    }

    [Fact]
    public async Task Silent_module_still_retried_within_5_back_offs_with_01_01_in_the_plan()
    {
        // BSI goes silent while the engine answers 01 01: BSI is retried every 5th cycle. Cycles in between send
        // nothing (01 01 not due) but do publish BSI's no-answer rows; they must wait at most the 250 ms back-off,
        // not until 01 01 is due (3 s), or BSI's recovery would stretch to many seconds.
        var plan = Plan(R("d", "bsi", ReadingService.Uds22, 0x1234)).Append(EngineFaultStatus.Request("engine")).ToList();
        var ch = new FakeChannel { Respond = (id, req) => id == Bsi ? throw new NoResponseException("x") : FakeChannel.Positive(id, req) };
        var clock = new ManualClock();
        var bsiTimes = new List<DateTimeOffset>();
        ch.OnSend = (id, req) => { if (id == Bsi) lock (bsiTimes) bsiTimes.Add(clock.GetUtcNow()); };
        var poller = new LivePoller(ch, TimeSpan.FromMilliseconds(500), clock);
        using var cts = new CancellationTokenSource();

        var run = poller.RunAsync(plan, cts.Token);
        // Drive the clock in 250 ms steps for 2.75 s of clock time (always less than the 3 s until 01 01 is due again).
        for (var step = 0; step < 11; step++)
        {
            await clock.TimerCreated.WaitAsync(TimeSpan.FromMilliseconds(500));
            clock.Advance(LivePoller.NoAnswerBackOff);
        }
        cts.Cancel();
        await run.WaitAsync(Guard);

        List<DateTimeOffset> times;
        lock (bsiTimes) times = bsiTimes.Distinct().ToList();
        // Strikes at 0 s (twice: the first cycle had 01 01's positive answer, so no back-off) and 0.25 s (silent),
        // then the retry on the 5th cycle, each cycle at most 250 ms apart.
        times.Should().HaveCountGreaterOrEqualTo(3, "the silent BSI is retried before 01 01 is due again");
        (times[2] - times[1]).Should().BeLessOrEqualTo(TimeSpan.FromMilliseconds(5 * 250));
    }

    [Fact]
    public void Engine_fault_status_decodes_mil_and_count()
    {
        EngineFaultStatus.TryParse(new byte[] { 0x82, 0x07, 0, 0 }, out var mil, out var count).Should().BeTrue();
        (mil, count).Should().Be((true, 2));
        EngineFaultStatus.TryParse(new byte[] { 0x7F, 0, 0, 0 }, out mil, out count).Should().BeTrue();
        (mil, count).Should().Be((false, 127));
        EngineFaultStatus.TryParse(null, out _, out _).Should().BeFalse();
        EngineFaultStatus.TryParse(Array.Empty<byte>(), out _, out _).Should().BeFalse();
        var req = EngineFaultStatus.Request("engine");
        req.Payload.Should().Equal(0x01, 0x01);
        (req.RequestId, req.ResponseId).Should().Be(((ushort)0x7E0, (ushort)0x7E8));
        req.MinInterval.Should().Be(TimeSpan.FromSeconds(3));
        LiveRequestPlan.IsAllowed(req.Payload).Should().BeTrue();
    }
}
