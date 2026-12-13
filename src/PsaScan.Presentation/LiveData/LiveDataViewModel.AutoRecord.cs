using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// Auto-record on fault (spec 6.7): with the toggle on, the poller also reads <c>01 01</c> every 3 s. The engine light
/// coming on, or a new stored engine code, starts a recording that begins with the last 60 s of cycles (kept in a
/// ring buffer the whole time live data runs) and has a ⚑ marker at the moment it happened. A recording already
/// running only gets the marker.
/// </summary>
public sealed partial class LiveDataViewModel
{
    public const string AutoRecordTip =
        "While live data runs, watch the engine light and the number of stored engine codes (checked every 3 s). " +
        "If the light comes on or a new code appears, a recording starts that includes the minute before, " +
        "with a ⚑ marker where it happened.";
    public const string AutoRecordBanner = "Engine fault detected – recording started (includes the last minute)";
    private const string AutoRecordMarkerBanner = "Engine fault detected – marker added to the recording";

    private readonly LiveCycleRing _ring = new();
    private readonly object _recordGate = new(); // the ring and the writer switch together: no cycle lost or doubled
    private volatile bool _autoRecordOn;
    private FaultTrigger? _trigger;               // poller thread; null when 01 01 is not polled this run
    private bool _recordingIsAuto;
    private (DateTimeOffset Time, string Note)? _pendingFault;
    private CancellationTokenSource? _pollCts;    // the current poller's own token: cancelled to restart it
    private volatile bool _restartForAutoRecord;
    private DeferredFault? _deferredFault;        // a writer fault raised while _recordGate was held

    private sealed record DeferredFault(LiveRecordingWriter Writer, Exception Error);

    /// <summary>The gate (tests check that nothing is dispatched while it is held).</summary>
    internal object RecordGate => _recordGate;

    /// <summary>The toolbar toggle; remembered in the user settings.</summary>
    [ObservableProperty] private bool autoRecordOnFault;
    /// <summary>False once the engine is known not to report <c>01 01</c>: the toggle is disabled, the tooltip says why.</summary>
    [ObservableProperty] private bool isAutoRecordAvailable = true;
    [ObservableProperty] private string autoRecordToolTip = AutoRecordTip;
    /// <summary>The dismissable banner above the table, or null when hidden.</summary>
    [ObservableProperty] private string? faultBanner;

    partial void OnAutoRecordOnFaultChanged(bool value)
    {
        _autoRecordOn = value;
        _settings.AutoRecordOnFault = value;
        // Turned off mid-run: the poller keeps sending 01 01 until the next Start, but its answers are ignored
        // (OnFaultStatus checks _autoRecordOn).
        if (value && IsPolling && _trigger is null && IsAutoRecordAvailable) RestartForAutoRecord();
    }

    /// <summary>
    /// Turned on mid-run: stops the poller so <c>RunAsync</c> starts a new one with <c>01 01</c> in the plan (after the
    /// support check if it was never done). The recording, ring buffer and rows carry on.
    /// </summary>
    private void RestartForAutoRecord()
    {
        if (Volatile.Read(ref _pollCts) is not { } pollCts) return;
        _restartForAutoRecord = true;
        try { pollCts.Cancel(); }
        catch (ObjectDisposedException) { _restartForAutoRecord = false; return; }
        StatusText = "Auto-record on: watching the engine light.";
    }

    [RelayCommand]
    private void DismissFaultBanner() => FaultBanner = null;

    /// <summary>After the PID support check: whether <c>01 01</c> can be read on this car.</summary>
    private void ApplyAutoRecordSupport(HashSet<byte>? support)
    {
        IsAutoRecordAvailable = support?.Contains(EngineFaultStatus.Pid) == true;
        AutoRecordToolTip = IsAutoRecordAvailable ? AutoRecordTip
            : support is null
                ? "Not available: the engine did not answer the standard OBD check, so the engine light can't be watched."
                : "Not available: this car's engine does not report the engine light (OBD 01 01).";
    }

    /// <summary>Poller thread: one <c>01 01</c> answer. Hands a trigger to the UI thread.</summary>
    private void OnFaultStatus(LiveSample status)
    {
        if (_trigger is not { } trigger || !EngineFaultStatus.TryParse(status.Raw, out var mil, out var count)) return;
        var note = trigger.Offer(mil, count); // keeps the baseline current even while the toggle is off
        if (note is null || !_autoRecordOn) return;
        _dispatch(() => OnEngineFault(status.Time, note));
    }

    /// <summary>UI thread.</summary>
    private void OnEngineFault(DateTimeOffset time, string note)
    {
        if (!IsPolling || !AutoRecordOnFault) return;
        if (Volatile.Read(ref _writer) is { } writer)
        {
            writer.AddMarker(new Marker(time, note));
            FaultBanner = AutoRecordMarkerBanner;
            StatusText = $"Marker added: {note}";
            return;
        }
        if (IsEndingRecording)
        {
            _pendingFault ??= (time, note); // the name box of the last recording is open: start once it closes
            return;
        }
        StartAutoRecording(time, note);
    }

    /// <summary>A trigger waited for the name box: start now (UI thread).</summary>
    private void StartPendingAutoRecording()
    {
        if (_pendingFault is not { } p) return;
        _pendingFault = null;
        if (IsPolling && AutoRecordOnFault && !IsRecording) StartAutoRecording(p.Time, p.Note);
    }

    private void StartAutoRecording(DateTimeOffset time, string note)
    {
        try
        {
            lock (_recordGate)
            {
                var cycles = _ring.Snapshot(_clock.GetUtcNow());
                var start = cycles.Count > 0 && cycles[0][0].Time < time ? cycles[0][0].Time : time;
                var writer = BeginRecording(start);
                // The buffered minute first, in time order, with the marker where it happened.
                foreach (var c in cycles.Where(c => c[0].Time <= time)) writer.Add(c);
                writer.AddMarker(new Marker(time, note));
                foreach (var c in cycles.Where(c => c[0].Time > time)) writer.Add(c);
                _recordingIsAuto = true;
                Volatile.Write(ref _writer, writer);
            }
            IsRecording = true;
            FaultBanner = AutoRecordBanner;
            StatusText = $"{note} – recording to {Path.GetFileName(_lastRecordingPath)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Engine fault detected, but the recording could not start: {ex.Message}";
        }
        RaiseDeferredFault(); // the pre-roll's write failed inside the gate: stop the recording now that it is out
    }

    /// <summary>
    /// The writer's Faulted handler. <c>writer.Add</c> runs inside <see cref="_recordGate"/> (OnCycle on the poller
    /// thread, StartAutoRecording on the UI thread), and the app's dispatch is a synchronous
    /// <c>Dispatcher.UIThread.Invoke</c>: dispatching from inside the gate could deadlock with the UI thread waiting
    /// for it. So a fault raised inside the gate is only captured here, and <see cref="RaiseDeferredFault"/> acts on it
    /// after the gate is released.
    /// </summary>
    private void OnWriterFaulted(LiveRecordingWriter writer, Exception ex)
    {
        if (Monitor.IsEntered(_recordGate))
        {
            Volatile.Write(ref _deferredFault, new DeferredFault(writer, ex));
            return;
        }
        DispatchRecordingFault(writer, ex);
    }

    /// <summary>Call only outside <see cref="_recordGate"/>: handles a fault captured inside it.</summary>
    private void RaiseDeferredFault()
    {
        if (Interlocked.Exchange(ref _deferredFault, null) is { } f) DispatchRecordingFault(f.Writer, f.Error);
    }

    private void DispatchRecordingFault(LiveRecordingWriter writer, Exception ex)
    {
        try { _dispatch(() => OnRecordingFault(writer, ex)); }
        catch { /* raised on the poller or timer thread: must not throw there */ }
    }

    private string AutoRecordingName()
    {
        var car = _connection.SelectedVehicle?.DisplayShortName;
        return car is null ? "Auto: engine fault" : $"{car} – Auto: engine fault";
    }
}
