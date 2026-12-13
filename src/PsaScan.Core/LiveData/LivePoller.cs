using PsaScan.Core.Transport;

namespace PsaScan.Core.LiveData;

/// <summary>
/// One polled value. <c>Raw</c> is the record (the bytes after the echoed identifier, i.e. what
/// <see cref="ReadingDecoder.Decode"/> takes), so a recording can be re-decoded later; null when there was no answer.
/// </summary>
public record LiveSample(DateTimeOffset Time, string ReadingId, byte[]? Raw, DecodedValue Value);

/// <summary>
/// The live data background loop. Polls every request of a plan once per cycle, back to back, and publishes
/// each finished cycle through <see cref="CycleCompleted"/> (raised on the polling thread).
/// <list type="bullet">
/// <item>Sessions are tracked per module (request id): <c>kwp21</c> needs KWP <c>10 C0</c>, <c>uds22</c> needs UDS
/// <c>10 03</c>, <c>obd01</c> needs none. A session is opened before the first request that needs it and re-opened
/// whenever the next request to that module needs the other one, so a <c>21</c> never follows <c>10 03</c>.</item>
/// <item>Tester present (<c>3E</c> KWP, <c>3E 00</c> UDS): checked for each module when its turn comes; if its
/// session is open and nothing was sent to it for 2 s, tester present goes first. Its answer is only checked
/// for failure (no answer or <c>7F</c>), which marks the session closed so it is re-opened straight away.</item>
/// <item>No answer / adapter error / session start refused: a strike against the module (and its session is
/// considered closed). A negative (<c>7F</c>) or mismatched answer gives no answer for that request only — the
/// module did answer, so it clears the strikes. A positive answer clears them too.</item>
/// <item>After 3 consecutive strikes a module is silent: the rest of its requests in that cycle are not sent, and
/// it is retried every 5th cycle. If every module is silent it is retried every cycle (each try costs a
/// timeout, so the loop never spins through empty cycles). A failed session start ends that module's cycle.</item>
/// <item>Cycles run back to back with no delay, except that a cycle in which no request got a positive answer is
/// followed by a 250 ms back-off (on the injected clock, cancellable), so an adapter that fails instantly cannot
/// turn the loop into a hot spin flooding <see cref="CycleCompleted"/>.</item>
/// <item>A request with <see cref="LiveRequest.MinInterval"/> (auto-record's <c>01 01</c>, every 3 s) is sent only when
/// that long has passed on the clock since it was last due; otherwise it is skipped. Skipping is not a failure: a
/// cycle in which nothing at all was due sends nothing, publishes nothing and waits until the next request is due
/// (no 250 ms back-off); if silent modules' no-answer rows were published, it waits at most 250 ms, so their retry
/// every 5th cycle keeps its pace.</item>
/// <item>Every payload (plan, session, tester present) is checked with <see cref="LiveRequestPlan.IsAllowed"/>.</item>
/// <item>Cancellation returns without an exception. <see cref="AdapterDisconnectedException"/> publishes a final
/// cycle where every reading is no answer, then is rethrown.</item>
/// </list>
/// </summary>
public sealed class LivePoller : IAsyncDisposable
{
    public static readonly TimeSpan TesterPresentAfter = TimeSpan.FromSeconds(2);
    public const int StrikesBeforeSkip = 3;
    public const int RetryEveryNthCycle = 5;
    /// <summary>Wait after a cycle in which no request got a positive answer, so a channel that fails instantly cannot spin.</summary>
    public static readonly TimeSpan NoAnswerBackOff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(3);

    private readonly IDiagnosticChannel _ch;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();
    private readonly Queue<(DateTimeOffset Time, int Ok)> _rateEvents = new();
    private Task? _running;
    private bool _disposed;
    private double _rate;

    private enum Session { None, Kwp, Uds }

    private sealed class ModuleState
    {
        public Session Session;
        public DateTimeOffset? LastSent;
        public int Strikes;
        public int SkippedCycles;
        public bool Silent => Strikes >= StrikesBeforeSkip;
    }

    public LivePoller(IDiagnosticChannel ch, TimeSpan timeout, TimeProvider clock)
    {
        _ch = ch ?? throw new ArgumentNullException(nameof(ch));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _timeout = timeout;
    }

    /// <summary>
    /// Raised once per full pass with one sample per reading of the plan, in plan order — except readings of a
    /// request with a <see cref="LiveRequest.MinInterval"/> that was not due this pass, which give no sample. A pass
    /// with no samples at all is not raised.
    /// </summary>
    public event Action<IReadOnlyList<LiveSample>>? CycleCompleted;

    /// <summary>Readings decoded Ok over the last 2 s (by the clock), per second. 0 when not running.</summary>
    public double ReadingsPerSecond => Volatile.Read(ref _rate);

    /// <summary>
    /// Polls until <paramref name="ct"/> is cancelled or the poller is disposed (then returns normally).
    /// Throws <see cref="InvalidOperationException"/> if the plan contains a payload live data may not send,
    /// before anything is sent. An empty plan returns at once.
    /// </summary>
    public Task RunAsync(IReadOnlyList<LiveRequest> plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var r in plan) Validate(r);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running is { IsCompleted: false })
                throw new InvalidOperationException("The live poller is already running.");
            if (plan.Count == 0) return Task.CompletedTask;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            _running = Task.Run(async () =>
            {
                try { await LoopAsync(plan, linked.Token).ConfigureAwait(false); }
                finally { linked.Dispose(); }
            }, CancellationToken.None);
            return _running;
        }
    }

    private static void Validate(LiveRequest r)
    {
        var p = r.Payload;
        var ok = p != null && LiveRequestPlan.IsAllowed(p) && r.Service switch
        {
            ReadingService.Obd01 => p.Length == 2 && p[0] == 0x01,
            ReadingService.Kwp21 => p.Length == 2 && p[0] == 0x21,
            ReadingService.Uds22 => p.Length == 3 && p[0] == 0x22,
            _ => false,
        };
        if (!ok)
            throw new InvalidOperationException(
                $"Live data may not send {Hex(p)} as {r.Service} to module '{r.ModuleId}'.");
    }

    private async Task LoopAsync(IReadOnlyList<LiveRequest> plan, CancellationToken ct)
    {
        var modules = new Dictionary<ushort, ModuleState>();
        foreach (var r in plan) modules.TryAdd(r.RequestId, new ModuleState());
        var readingCount = plan.Sum(r => r.Readings.Count);
        var lastDue = new DateTimeOffset?[plan.Count]; // per plan index: when an interval request was last due
        lock (_rateEvents) _rateEvents.Clear();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var attempt = ChooseModules(modules);
                var done = new HashSet<ushort>(); // modules whose remaining requests are not sent this cycle
                var samples = new List<LiveSample>(readingCount);
                var anyPositive = false;
                var anySent = false;
                DateTimeOffset? nextDue = null; // earliest time a skipped interval request is due again

                for (var i = 0; i < plan.Count; i++)
                {
                    var req = plan[i];
                    ct.ThrowIfCancellationRequested();
                    if (req.MinInterval is { } interval)
                    {
                        var now0 = _clock.GetUtcNow();
                        if (lastDue[i] is { } last && now0 - last < interval)
                        {
                            var due = last + interval;
                            if (nextDue is null || due < nextDue) nextDue = due;
                            continue; // not due: no request, no sample
                        }
                        lastDue[i] = now0;
                    }

                    var m = modules[req.RequestId];
                    if (!attempt.Contains(req.RequestId) || done.Contains(req.RequestId))
                    {
                        AddNoAnswer(samples, req);
                        continue;
                    }

                    anySent = true;
                    var (data, stopModule) = await PollAsync(req, m, ct).ConfigureAwait(false);
                    if (stopModule) done.Add(req.RequestId);
                    if (data == null)
                    {
                        AddNoAnswer(samples, req);
                        continue;
                    }

                    anyPositive = true;
                    var now = _clock.GetUtcNow();
                    var ok = 0;
                    foreach (var r in req.Readings)
                    {
                        var v = ReadingDecoder.Decode(r, data);
                        if (v.Status == ValueStatus.Ok) ok++;
                        samples.Add(new LiveSample(now, r.Id, data, v));
                    }
                    RecordRate(now, ok);
                }

                RecordRate(_clock.GetUtcNow(), 0);
                if (samples.Count > 0) CycleCompleted?.Invoke(samples);
                if (anySent)
                {
                    if (!anyPositive) await Task.Delay(NoAnswerBackOff, _clock, ct).ConfigureAwait(false);
                }
                else
                {
                    // Nothing was sent. Only interval requests not yet due (e.g. 01 01 alone): not a failure, so no
                    // back-off; wait until the next one is due instead of spinning. But if silent modules gave no-answer
                    // rows, wait at most the back-off, so their every-5th-cycle retry is not stretched to the interval.
                    var wait = nextDue is { } d ? d - _clock.GetUtcNow() : NoAnswerBackOff;
                    if (samples.Count > 0 && wait > NoAnswerBackOff) wait = NoAnswerBackOff;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, _clock, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop, page leave or app close: return quietly.
        }
        catch (AdapterDisconnectedException)
        {
            Volatile.Write(ref _rate, 0);
            var final = new List<LiveSample>(readingCount);
            foreach (var req in plan) AddNoAnswer(final, req);
            CycleCompleted?.Invoke(final);
            throw;
        }
        finally
        {
            Volatile.Write(ref _rate, 0);
        }
    }

    /// <summary>Which modules are tried this cycle: active ones, plus silent ones whose 5th cycle it is.</summary>
    private static HashSet<ushort> ChooseModules(Dictionary<ushort, ModuleState> modules)
    {
        var attempt = new HashSet<ushort>();
        foreach (var (id, m) in modules)
        {
            if (!m.Silent) attempt.Add(id);
            else if (m.SkippedCycles >= RetryEveryNthCycle - 1)
            {
                m.SkippedCycles = 0;
                attempt.Add(id);
            }
            else m.SkippedCycles++;
        }

        if (attempt.Count == 0)
        {
            // Everything is silent (e.g. ignition off): retry all rather than spin through empty cycles.
            foreach (var (id, m) in modules)
            {
                m.SkippedCycles = 0;
                attempt.Add(id);
            }
        }
        return attempt;
    }

    /// <summary>Sends one plan request (with session start / tester present as needed). Returns the record, or null.</summary>
    private async Task<(byte[]? Data, bool StopModule)> PollAsync(LiveRequest req, ModuleState m, CancellationToken ct)
    {
        var needed = req.Service switch
        {
            ReadingService.Kwp21 => Session.Kwp,
            ReadingService.Uds22 => Session.Uds,
            _ => Session.None,
        };

        if (needed != Session.None)
        {
            if (m.Session == needed && m.LastSent is { } last && _clock.GetUtcNow() - last >= TesterPresentAfter)
            {
                var tp = needed == Session.Kwp ? new byte[] { 0x3E } : new byte[] { 0x3E, 0x00 };
                var tpResp = await TrySendAsync(req, tp, m, ct).ConfigureAwait(false);
                if (tpResp == null || tpResp.Length == 0 || tpResp[0] == 0x7F) m.Session = Session.None;
            }

            if (m.Session != needed)
            {
                m.Session = Session.None;
                var start = needed == Session.Kwp ? new byte[] { 0x10, 0xC0 } : new byte[] { 0x10, 0x03 };
                var resp = await TrySendAsync(req, start, m, ct).ConfigureAwait(false);
                if (resp is not { Length: >= 2 } || resp[0] != 0x50 || resp[1] != start[1])
                {
                    Strike(m);
                    return (null, true);
                }
                m.Session = needed;
            }
        }

        var answer = await TrySendAsync(req, req.Payload, m, ct).ConfigureAwait(false);
        if (answer == null)
        {
            Strike(m);
            return (null, m.Silent);
        }

        if (answer.Length > 0 && answer[0] == 0x7F)
        {
            m.Strikes = 0;
            // "Service not supported in active session": the ECU dropped our session; reopen next time.
            if (answer.Length >= 3 && answer[2] is 0x7E or 0x7F) m.Session = Session.None;
            return (null, false);
        }

        var echo = req.Payload.Length; // 41 xx / 61 xx / 62 hh ll
        if (answer.Length < echo || answer[0] != req.Payload[0] + 0x40
            || !answer.AsSpan(1, echo - 1).SequenceEqual(req.Payload.AsSpan(1)))
            return (null, false); // mismatched echo: not this request's answer

        m.Strikes = 0;
        m.SkippedCycles = 0;
        return (answer[echo..], false);
    }

    private static void Strike(ModuleState m)
    {
        m.Strikes++;
        m.Session = Session.None; // reopen on the next attempt
    }

    /// <summary>Sends one payload; null on no answer or adapter error. Disconnect and our cancellation propagate.</summary>
    private async Task<byte[]?> TrySendAsync(LiveRequest req, byte[] payload, ModuleState m, CancellationToken ct)
    {
        if (!LiveRequestPlan.IsAllowed(payload))
            throw new InvalidOperationException($"Live data may not send {Hex(payload)}.");
        try
        {
            return await _ch.SendAsync(req.RequestId, req.ResponseId, payload, _timeout, ct).ConfigureAwait(false);
        }
        catch (NoResponseException) { return null; }
        catch (AdapterException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally
        {
            m.LastSent = _clock.GetUtcNow();
        }
    }

    private void AddNoAnswer(List<LiveSample> samples, LiveRequest req)
    {
        var now = _clock.GetUtcNow();
        foreach (var r in req.Readings)
            samples.Add(new LiveSample(now, r.Id, null,
                new DecodedValue(r.Id, ValueStatus.NoAnswer, null, null, r.Params.Count > 0 ? r.Params[0].Units : null)));
    }

    private void RecordRate(DateTimeOffset now, int ok)
    {
        lock (_rateEvents)
        {
            if (ok > 0) _rateEvents.Enqueue((now, ok));
            while (_rateEvents.Count > 0 && _rateEvents.Peek().Time <= now - RateWindow) _rateEvents.Dequeue();
            var sum = 0;
            foreach (var e in _rateEvents) sum += e.Ok;
            Volatile.Write(ref _rate, sum / RateWindow.TotalSeconds);
        }
    }

    private static string Hex(byte[]? d) => d == null ? "(null)" : string.Join(" ", d.Select(b => b.ToString("X2")));

    /// <summary>Stops a running loop (cancel, then wait up to 3 s). Does not dispose the channel, which it does not own.</summary>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            running = _running;
        }
        _disposeCts.Cancel();
        if (running != null)
        {
            try { await running.WaitAsync(DisposeTimeout).ConfigureAwait(false); }
            catch { /* the loop's own error, or it did not stop in time: closing must not hang or throw */ }
        }
        if (running == null || running.IsCompleted) _disposeCts.Dispose();
    }
}
