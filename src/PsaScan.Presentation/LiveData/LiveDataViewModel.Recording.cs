using System.Globalization;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>Recording, markers, replay and CSV export.</summary>
public sealed partial class LiveDataViewModel
{
    // ---- recording ----------------------------------------------------------------------------------------

    private volatile bool _shuttingDown;

    /// <summary>
    /// The app is closing (the window's close path, before the connection is closed): a recording that ends from
    /// here on is saved under its suggested name without asking.
    /// </summary>
    public void BeginShutdown() => _shuttingDown = true;

    private bool CanToggleRecord() => IsPolling && !IsEndingRecording;

    [RelayCommand(CanExecute = nameof(CanToggleRecord))]
    private async Task ToggleRecordAsync()
    {
        if (!CanToggleRecord()) return; // ExecuteAsync does not check CanExecute
        if (IsRecording)
        {
            await StopRecordingAsync(announce: true);
            return;
        }
        try
        {
            var writer = BeginRecording(_clock.GetUtcNow());
            _recordingIsAuto = false;
            Volatile.Write(ref _writer, writer);
            IsRecording = true;
            StatusText = $"Recording to {Path.GetFileName(_lastRecordingPath)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not start recording: {ex.Message}";
        }
    }

    /// <summary>
    /// Creates the recording file and its writer (not yet receiving cycles: the caller publishes it in
    /// <c>_writer</c>). <paramref name="start"/> is the header's start: now, or the first pre-roll cycle's time.
    /// </summary>
    private LiveRecordingWriter BeginRecording(DateTimeOffset start)
    {
        Directory.CreateDirectory(_recordingsFolder);
        var path = NewRecordingPath();
        var header = new RecordingHeader(AppVersion, _connection.Vin, _connection.Channel?.Description ?? "Unknown",
            start, _polled.Select(r => new RecordedReading(r.Id, r.Name, r.Units.Length == 0 ? null : r.Units,
                r.Definition?.Source ?? "", r.Verified, _settings.IsChecked(r.Id))).ToList());
        var writer = _openRecordingFile?.Invoke(path) is { } stream
            ? LiveRecordingWriter.Create(stream, header, _clock)
            : LiveRecordingWriter.Create(path, header, _clock);
        writer.Faulted += ex => OnWriterFaulted(writer, ex); // never dispatches inside _recordGate
        _recordingStart = start;
        RecordingElapsed = _clock.GetUtcNow() - start;
        _lastRecordingPath = path;
        return writer;
    }

    private string NewRecordingPath()
    {
        var stem = "psa-live-" + _clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(_recordingsFolder, stem + ".psalive");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(_recordingsFolder, $"{stem}-{n}.psalive");
        return path;
    }

    /// <summary>Runs inside dispatch (see the Faulted handler): the whole stop starts on the UI thread.</summary>
    private void OnRecordingFault(LiveRecordingWriter writer, Exception ex)
    {
        // The message first: StopRecordingAsync turns IsRecording off straight away, and whoever sees that (the page,
        // a test) must already see why.
        StatusText = $"Recording stopped: {ex.Message}";
        if (ReferenceEquals(Volatile.Read(ref _writer), writer)) _ = StopRecordingAsync(announce: false);
    }

    /// <summary>
    /// Ends the recording: asks for its name (Cancel or a blank answer keeps the suggestion), writes it into the file,
    /// closes the file and renames it to the name. The file keeps its timestamp name until here, so a crash leaves a
    /// replayable file. A rename that fails leaves the timestamp name and says so.
    /// </summary>
    private async Task StopRecordingAsync(bool announce)
    {
        var writer = Interlocked.Exchange(ref _writer, null); // no more samples from here on
        IsRecording = false;
        if (writer is null) return;
        var auto = _recordingIsAuto;
        _recordingIsAuto = false;
        IsEndingRecording = true; // Record stays off until the name box, closing and renaming are done
        try { await EndRecordingAsync(writer, _lastRecordingPath, announce, auto); }
        finally
        {
            OnUi(() =>
            {
                IsEndingRecording = false;
                StartPendingAutoRecording(); // a fault while the name box was open
            });
        }
    }

    private async Task EndRecordingAsync(LiveRecordingWriter writer, string? path, bool announce, bool auto)
    {
        string? status = null;

        var name = auto ? AutoRecordingName() : SuggestName(_polled);
        if (!_shuttingDown) // the app is closing: no name box, the suggestion is the name
        {
            try
            {
                var answer = await AskNameOnUiAsync(name);
                if (!string.IsNullOrWhiteSpace(answer)) name = answer.Trim();
            }
            catch (Exception) { /* the box failed: the suggestion will do */ }
        }

        try
        {
            writer.SetName(name); // a faulted writer ignores this
            await writer.DisposeAsync();
        }
        catch (Exception ex) { status = $"Recording stopped: {ex.Message}"; }

        if (path is not null && File.Exists(path))
        {
            var target = UniquePath(Path.GetDirectoryName(path)!, LiveRecording.SuggestFileName(name));
            try
            {
                if (!string.Equals(target, path, StringComparison.Ordinal)) File.Move(path, target);
                if (ReferenceEquals(_lastRecordingPath, path) || _lastRecordingPath == path) _lastRecordingPath = target;
                if (announce && status is null) status = $"Recording saved: {Path.GetFileName(target)}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status = $"Recording saved as {Path.GetFileName(path)} (couldn't rename: {ex.Message})";
            }
        }
        OnUi(() =>
        {
            if (status is not null) StatusText = status;
            ExportCsvCommand.NotifyCanExecuteChanged();
        });
    }

    /// <summary>
    /// Bound state changes after an await go through dispatch: on the fault path (started on the poller or flush-timer
    /// thread) the continuation after the name box may run on any thread. On the UI thread dispatch runs it at once.
    /// </summary>
    private void OnUi(Action action)
    {
        try { _dispatch(action); }
        catch (Exception) { /* the UI is gone: nothing left to show */ }
    }

    /// <summary>Runs the name box on the UI thread (the fault and adapter-loss paths start on other threads).</summary>
    private Task<string?> AskNameOnUiAsync(string suggestion)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _dispatch(async () =>
            {
                try { tcs.TrySetResult(await _askRecordingName(suggestion)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
        }
        catch (Exception ex) { tcs.TrySetException(ex); }
        return tcs.Task;
    }

    private static string UniquePath(string folder, string stem)
    {
        var path = Path.Combine(folder, stem + ".psalive");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{stem} ({n}).psalive");
        return path;
    }

    [RelayCommand(CanExecute = nameof(IsRecording))]
    private void Mark(string? note)
    {
        var writer = Volatile.Read(ref _writer);
        if (writer is null) return;
        writer.AddMarker(new Marker(_clock.GetUtcNow(), string.IsNullOrWhiteSpace(note) ? null : note.Trim()));
        StatusText = "Marker added";
    }

    // ---- replay and export --------------------------------------------------------------------------------

    [RelayCommand]
    private async Task OpenReplayAsync()
    {
        LiveRecordingFile file;
        string? path;
        try
        {
            path = await _pickRecording();
            if (string.IsNullOrEmpty(path)) return;
            file = LiveRecording.Read(path);
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open the recording: {ex.Message}";
            return;
        }

        await StopAsync();
        if (Replay is null) _liveRows = Rows.ToList();
        else DetachReplay();
        var rows = file.Header.Readings.Select(h =>
        {
            var def = _catalog.Find(h.Id);
            return new LiveReadingRowViewModel(h.Id, h.Name, h.Units, def is null ? "" : ModuleName(def.ModuleId),
                h.Verified, h.Checked || _settings.IsChecked(h.Id), def, historyWindow: null);
        }).ToList();
        SetRows(rows);
        Replay = new ReplayViewModel(path, file, rows, _clock, _dispatch, _pickRecording, s => StatusText = s);
        Replay.PropertyChanged += OnReplayPropertyChanged;
        StatusText = $"Replaying {Replay.FileName}" + (file.WasTruncated ? " (the last line was cut off)" : "");
    }

    [RelayCommand]
    private void CloseReplay()
    {
        if (Replay is null) return;
        DetachReplay();
        Replay = null;
        SetRows(_liveRows ?? new List<LiveReadingRowViewModel>());
        _liveRows = null;
        StatusText = "";
    }

    private void DetachReplay()
    {
        if (Replay is null) return;
        Replay.PropertyChanged -= OnReplayPropertyChanged;
        Replay.Dispose();
        IsComparing = false;
    }

    private void OnReplayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplayViewModel.Comparison) && ReferenceEquals(sender, Replay)) ShowComparison(Replay!.Comparison);
    }

    /// <summary>
    /// Puts the comparison's figures on the rows: A's rows get theirs, readings only in B get a row of their own (no A
    /// value; the slider does not move them). With null, B's rows go and the figures are cleared.
    /// </summary>
    private void ShowComparison(ComparisonViewModel? comparison)
    {
        foreach (var row in Rows.Where(r => r.OnlyInComparison).ToList()) RemoveRowCore(row);
        foreach (var row in Rows) row.Comparison = comparison?.RowFor(row.Id);
        if (comparison is not null)
        {
            foreach (var c in comparison.Rows.Where(c => !c.InA && !_rowById.ContainsKey(c.Id)))
            {
                var def = _catalog.Find(c.Id);
                var row = new LiveReadingRowViewModel(c.Id, c.Name, c.Units, def is null ? "" : ModuleName(def.ModuleId),
                    def?.Verified ?? false, _settings.IsChecked(c.Id), def, historyWindow: null) { OnlyInComparison = true, Comparison = c };
                _rowById[row.Id] = row;
                Rows.Add(row);
            }
        }
        IsComparing = comparison is not null;
    }

    private bool CanExportCsv() => Replay is not null || _lastRecordingPath is not null;

    [RelayCommand(CanExecute = nameof(CanExportCsv))]
    private async Task ExportCsvAsync()
    {
        try
        {
            LiveRecordingFile file;
            string name;
            if (Replay is not null) (file, name) = (Replay.File, Replay.FileName);
            else if (_lastRecordingPath is not null) (file, name) = (LiveRecording.Read(_lastRecordingPath), Path.GetFileName(_lastRecordingPath));
            else return;
            using var text = new StringWriter(CultureInfo.InvariantCulture);
            LiveRecording.ExportCsv(file, text);
            StatusText = await _saver.SaveTextAsync(Path.ChangeExtension(name, ".csv"), text.ToString()) ? "CSV saved" : "CSV not saved";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not export the CSV: {ex.Message}";
        }
    }
}
