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
            if (vehicle.Modules.Any(m => m.Id == EngineModule) && !await EnsureEngineModelAsync(ch, vehicle, scope.Token))
            {
                StatusText = "Could not tell which engine ECU the car has – choose it, then press Start.";
                return;
            }

            var notes = new List<string>();
            if (Rows.Any(r => r.Definition?.Service == ReadingService.Obd01))
            {
                if (_pidSupport is null || !ReferenceEquals(_pidChannel, ch))
                {
                    _pidSupport = await ObdPidSupport.QueryAsync(ch, _timeout, scope.Token);
                    _pidChannel = _pidSupport is null ? null : ch;
                }
                ApplyPidSupport(_pidSupport, notes);
            }

            var modules = vehicle.Modules.Select(m => m.Id).ToHashSet();
            var polled = Rows.Where(r => r.Definition is not null && modules.Contains(r.Definition.ModuleId)).ToList();
            foreach (var r in Rows) r.Reset();
            foreach (var r in Rows.Except(polled)) r.ValueText = "not on this car";
            if (polled.Count == 0)
            {
                StatusText = notes.Count > 0 ? string.Join(" ", notes) : "None of these readings are on this car.";
                return;
            }

            var plan = LiveRequestPlan.Build(vehicle, polled.Select(r => r.Definition!));
            _polled = polled;
            var buffer = _buffer = new LiveSampleBuffer();
            var poller = _poller = new LivePoller(ch, _timeout, _clock);
            poller.CycleCompleted += c => OnCycle(buffer, c);
            var cts = _cts = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
            StatusText = notes.Count > 0 ? string.Join(" ", notes) : "Reading live data";
            started = true;
            _run = RunAsync(poller, plan, scope, cts, _connection.RawChannel);
        }
        catch (AdapterDisconnectedException) { lost = true; }
        catch (OperationCanceledException) { StatusText = "Stopped"; }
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

    /// <summary>Swaps preset rail pressure rows for the PID the car supports; removes unsupported standard readings.</summary>
    private void ApplyPidSupport(HashSet<byte>? support, List<string> notes)
    {
        foreach (var row in Rows.Where(r => r.FromRailPreset).ToList())
        {
            row.FromRailPreset = false;
            if (support is null || RailPressureId(support) is not { } id || id == row.Id) continue;
            if (_rowById.ContainsKey(id)) { RemoveRowCore(row); continue; }
            var replacement = NewRow(_catalog.Find(id)!);
            Rows[Rows.IndexOf(row)] = replacement;
            GraphedRows.Remove(row);
            _rowById.Remove(row.Id);
            _rowById[id] = replacement;
        }

        var unsupported = Rows.Where(r => r.Definition is { Service: ReadingService.Obd01 } d
                                          && (support is null || !support.Contains((byte)d.Identifier))).ToList();
        foreach (var r in unsupported) RemoveRowCore(r);
        if (support is null && unsupported.Count > 0) notes.Add("Engine did not answer standard readings.");
        else if (unsupported.Count > 0) notes.Add("Not supported by this car: " + string.Join(", ", unsupported.Select(r => r.Name)) + ".");
    }

    private async Task RunAsync(LivePoller poller, IReadOnlyList<LiveRequest> plan, ConnectionViewModel.OperationScope scope,
        CancellationTokenSource cts, IDiagnosticChannel? raw)
    {
        var lost = false;
        string? error = null;
        try { await poller.RunAsync(plan, cts.Token); }
        catch (AdapterDisconnectedException) { lost = true; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }

        await poller.DisposeAsync();
        ApplyPending(_buffer); // the last values, e.g. the poller's final "no answer" cycle
        await StopRecordingAsync(null);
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
            Volatile.Read(ref _writer)?.Add(cycle);
            if (buffer.Offer(cycle, _clock.GetUtcNow())) _dispatch(() => ApplyPending(buffer));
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
