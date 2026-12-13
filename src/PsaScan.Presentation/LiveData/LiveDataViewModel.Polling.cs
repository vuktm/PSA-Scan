using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;

namespace PsaScan.Presentation.LiveData;

/// <summary>Start / stop, the PID support check and the coalesced UI updates.</summary>
public sealed partial class LiveDataViewModel
{
    // ---- polling ------------------------------------------------------------------------------------------

    private bool CanStart() => !IsRunning && _connection.IsConnected && _connection.Channel is not null
        && _connection.SelectedVehicle is not null && !_connection.IsOperationRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (IsRunning) return;
        if (Replay is not null) CloseReplay();
        var vehicle = _connection.SelectedVehicle;
        var ch = _connection.Channel;
        if (vehicle is null || ch is null) { StatusText = "Connect to the car first."; return; }
        if (Rows.Count == 0) { StatusText = "Add readings or pick a preset first."; return; }

        var scope = _scope = _connection.BeginOperation();
        IsRunning = true;
        var started = false;
        var lost = false;
        try
        {
            // Without a known engine model the standard OBD rows and other modules' rows are still read; only the
            // engine model rows wait for a choice (see NeedsModel).
            var modelKnown = !vehicle.Modules.Any(m => m.Id == EngineModule) || await EnsureEngineModelAsync(ch, vehicle, scope.Token);
            scope.Token.ThrowIfCancellationRequested(); // Stop during detection: leave rows and status alone
            var waiting = modelKnown ? new List<LiveReadingRowViewModel>() : Rows.Where(NeedsModel).ToList();
            if (!modelKnown && waiting.Count == Rows.Count)
            {
                StatusText = "Could not tell which engine ECU the car has – choose it, then press Start.";
                return;
            }

            var notes = new List<string>();
            if (Rows.Any(r => r.Definition?.Service == ReadingService.Obd01) || AutoRecordOnFault)
            {
                if (_pidSupport is null || !ReferenceEquals(_pidChannel, ch))
                {
                    _pidSupport = await ObdPidSupport.QueryAsync(ch, _timeout, scope.Token);
                    _pidChannel = _pidSupport is null ? null : ch;
                }
                scope.Token.ThrowIfCancellationRequested();
                ApplyPidSupport(_pidSupport, notes);
                ApplyAutoRecordSupport(_pidSupport);
            }

            var modules = vehicle.Modules.Select(m => m.Id).ToHashSet();
            var polled = Rows.Where(r => r.Definition is not null && modules.Contains(r.Definition.ModuleId) && !waiting.Contains(r)).ToList();
            foreach (var r in Rows) r.Reset();
            foreach (var r in Rows.Except(polled)) r.ValueText = waiting.Contains(r) ? "choose engine type" : "not on this car";
            if (polled.Count == 0)
            {
                StatusText = notes.Count > 0 ? string.Join(" ", notes) : "None of these readings are on this car.";
                return;
            }

            var plan = LiveRequestPlan.Build(vehicle, polled.Select(r => r.Definition!));
            _pendingFault = null;
            _ring.Clear();
            _polled = polled;
            var buffer = _buffer = new LiveSampleBuffer();
            var cts = _cts = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
            if (waiting.Count > 0) notes.Add("Engine readings need the engine type – choose it, then press Stop and Start.");
            StatusText = notes.Count > 0 ? string.Join(" ", notes) : "Reading live data";
            started = true;
            IsPolling = true;
            _run = RunAsync(ch, plan, buffer, scope, cts, _connection.RawChannel);
        }
        catch (AdapterDisconnectedException) { lost = true; }
        catch (OperationCanceledException) { if (Replay is null) StatusText = "Stopped"; }
        catch (Exception ex) { StatusText = $"Could not start: {ex.Message}"; }
        finally
        {
            if (!started)
            {
                _scope = null;
                IsRunning = false;
                scope.Dispose();
            }
        }
        if (lost) await AdapterLostAsync();
    }

    /// <summary>An engine reading of a specific ECU model, which cannot be read before the model is known.</summary>
    private bool NeedsModel(LiveReadingRowViewModel r) => r.Definition is { EcuModel: not null } d && d.ModuleId == EngineModule;

    /// <summary>
    /// Swaps preset rail pressure rows for the PID the car supports; removes the standard readings the car positively
    /// reported as unsupported. With no answer to the support check (<paramref name="support"/> null: ignition off, a
    /// slow ECU) nothing is removed or swapped: the rows show "no answer" and the check is asked again on the next Start.
    /// </summary>
    private void ApplyPidSupport(HashSet<byte>? support, List<string> notes)
    {
        if (support is null)
        {
            if (Rows.Any(r => r.Definition?.Service == ReadingService.Obd01)) notes.Add("Engine did not answer standard readings.");
            return;
        }

        foreach (var row in Rows.Where(r => r.FromRailPreset).ToList())
        {
            row.FromRailPreset = false;
            if (RailPressureId(support) is not { } id || id == row.Id) continue;
            if (_rowById.ContainsKey(id)) { PresetRowReplaced(row.Id, id); RemoveRowCore(row); continue; }
            PresetRowReplaced(row.Id, id);
            var replacement = NewRow(_catalog.Find(id)!);
            Rows[Rows.IndexOf(row)] = replacement;
            GraphedRows.Remove(row);
            _rowById.Remove(row.Id);
            _rowById[id] = replacement;
        }

        var unsupported = Rows.Where(r => r.Definition is { Service: ReadingService.Obd01 } d
                                          && !support.Contains((byte)d.Identifier)).ToList();
        foreach (var r in unsupported) { PresetRowReplaced(r.Id, null); RemoveRowCore(r); }
        if (unsupported.Count > 0) notes.Add("Not supported by this car: " + string.Join(", ", unsupported.Select(r => r.Name)) + ".");
    }

    /// <summary>
    /// Runs the poller until Stop, a disconnect or an error. Turning auto-record on mid-run restarts the poller with
    /// <c>01 01</c> added (<see cref="RestartForAutoRecord"/>); the recording, the ring buffer, the rows' min/max and
    /// graph history carry on, since only the poller is replaced.
    /// </summary>
    private async Task RunAsync(IDiagnosticChannel ch, IReadOnlyList<LiveRequest> basePlan, LiveSampleBuffer buffer,
        ConnectionViewModel.OperationScope scope, CancellationTokenSource cts, IDiagnosticChannel? raw)
    {
        var lost = false;
        string? error = null;
        LivePoller poller;
        while (true)
        {
            var plan = basePlan;
            var watchFaults = AutoRecordOnFault && _pidSupport?.Contains(EngineFaultStatus.Pid) == true;
            if (watchFaults) plan = plan.Append(EngineFaultStatus.Request(EngineModule)).ToList();
            _trigger = watchFaults ? new FaultTrigger() : null; // a new baseline from the first 01 01 answer
            poller = _poller = new LivePoller(ch, _timeout, _clock);
            poller.CycleCompleted += c => OnCycle(buffer, c);
            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            _restartForAutoRecord = false; // before publishing pollCts: a toggle from here on restarts this poller
            Volatile.Write(ref _pollCts, pollCts);
            try { await poller.RunAsync(plan, pollCts.Token); }
            catch (AdapterDisconnectedException) { lost = true; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }
            Volatile.Write(ref _pollCts, null);

            if (lost || error is not null || cts.IsCancellationRequested || !_restartForAutoRecord) break;
            await poller.DisposeAsync();
            try
            {
                if (_pidSupport is null || !ReferenceEquals(_pidChannel, ch))
                {
                    _pidSupport = await ObdPidSupport.QueryAsync(ch, _timeout, cts.Token);
                    _pidChannel = _pidSupport is null ? null : ch;
                }
                ApplyAutoRecordSupport(_pidSupport);
            }
            catch (AdapterDisconnectedException) { lost = true; break; }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { error = ex.Message; break; }
        }

        await poller.DisposeAsync();
        ApplyPending(_buffer); // the last values, e.g. the poller's final "no answer" cycle
        IsPolling = false; // before the name box can hold us up: no new recording on a poller that is gone
        await StopRecordingAsync(announce: false);
        _pendingFault = null;
        _trigger = null;
        _ring.Clear();
        _poller = null;
        _cts = null;
        _scope = null;
        cts.Dispose();
        ReadingsPerSecond = 0;
        IsRunning = false;
        scope.Dispose();

        if (lost || (raw is { IsOpen: false } && ReferenceEquals(_connection.RawChannel, raw))) await AdapterLostAsync();
        else StatusText = error is null ? "Stopped" : $"Live data stopped: {error}";
    }

    /// <summary>Stops polling and closes any recording (Stop button, page leave). Safe to call when not running.</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    public async Task StopAsync()
    {
        Replay?.Pause();
        if (!IsRunning) return;
        var run = _run;
        try
        {
            if (run is null || run.IsCompleted) _scope?.Cancel(); // still starting (detection / support query)
            else _cts?.Cancel();
        }
        catch (ObjectDisposedException) { /* finished meanwhile */ }
        if (run is not null) await run;
    }

    /// <summary>Poller thread. Never throws: an exception would stop the poller.</summary>
    internal void OnCycle(IReadOnlyList<LiveSample> cycle) => OnCycle(_buffer, cycle);

    private void OnCycle(LiveSampleBuffer buffer, IReadOnlyList<LiveSample> cycle)
    {
        try
        {
            // Auto-record's 01 01 answer is not a table reading: it goes to the trigger only, never to a recording.
            LiveSample? status = null;
            if (cycle.Any(s => s.ReadingId == EngineFaultStatus.ReadingId))
            {
                status = cycle.First(s => s.ReadingId == EngineFaultStatus.ReadingId);
                cycle = cycle.Where(s => s.ReadingId != EngineFaultStatus.ReadingId).ToList();
            }
            if (cycle.Count > 0)
            {
                var now = _clock.GetUtcNow();
                lock (_recordGate)
                {
                    // Nothing is dispatched in here: a write failure is only captured (OnWriterFaulted)...
                    _ring.Add(cycle, now);
                    Volatile.Read(ref _writer)?.Add(cycle);
                }
                RaiseDeferredFault(); // ...and handled here, with the gate released
                if (buffer.Offer(cycle, now)) _dispatch(() => ApplyPending(buffer));
            }
            if (status is not null) OnFaultStatus(status);
        }
        catch (Exception ex)
        {
            try { _dispatch(() => StatusText = $"Live data problem: {ex.Message}"); }
            catch { /* the UI is gone: nothing left to tell */ }
        }
    }

    /// <summary>UI thread: shows the buffered values.</summary>
    private void ApplyPending(LiveSampleBuffer buffer)
    {
        if (!ReferenceEquals(buffer, _buffer)) return; // from a run that has ended
        try
        {
            foreach (var (s, min, max) in buffer.Drain())
            {
                if (!_rowById.TryGetValue(s.ReadingId, out var row)) continue;
                row.Show(s.Value, min, max);
                if (s.Value is { Status: ValueStatus.Ok, Number: double d }) row.History.Add(s.Time, d);
            }
            ReadingsPerSecond = _poller?.ReadingsPerSecond ?? 0;
            if (IsRecording) RecordingElapsed = _clock.GetUtcNow() - _recordingStart;
        }
        catch (Exception ex)
        {
            StatusText = $"Live data problem: {ex.Message}";
        }
    }
}
