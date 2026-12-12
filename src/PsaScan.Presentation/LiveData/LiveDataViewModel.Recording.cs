using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.LiveData;

namespace PsaScan.Presentation.LiveData;

/// <summary>Recording, markers, replay and CSV export.</summary>
public sealed partial class LiveDataViewModel
{
    // ---- recording ----------------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private async Task ToggleRecordAsync()
    {
        if (IsRecording)
        {
            await StopRecordingAsync($"Recording saved: {Path.GetFileName(_lastRecordingPath)}");
            return;
        }
        try
        {
            Directory.CreateDirectory(_recordingsFolder);
            var path = NewRecordingPath();
            var header = new RecordingHeader(AppVersion, _connection.Vin, _connection.Channel?.Description ?? "Unknown",
                _clock.GetUtcNow(), _polled.Select(r => new RecordedReading(r.Id, r.Name, r.Units.Length == 0 ? null : r.Units,
                    r.Definition?.Source ?? "", r.Verified, _settings.IsChecked(r.Id))).ToList());
            var writer = _openRecordingFile?.Invoke(path) is { } stream
                ? LiveRecordingWriter.Create(stream, header, _clock)
                : LiveRecordingWriter.Create(path, header, _clock);
            writer.Faulted += ex =>
            {
                try { _dispatch(() => OnRecordingFault(writer, ex)); }
                catch { /* raised on the poller or timer thread: must not throw there */ }
            };
            _recordingStart = _clock.GetUtcNow();
            RecordingElapsed = TimeSpan.Zero;
            _lastRecordingPath = path;
            Volatile.Write(ref _writer, writer);
            IsRecording = true;
            StatusText = $"Recording to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not start recording: {ex.Message}";
        }
    }

    private string NewRecordingPath()
    {
        var stem = "psa-live-" + _clock.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(_recordingsFolder, stem + ".psalive");
        for (var n = 2; File.Exists(path); n++) path = Path.Combine(_recordingsFolder, $"{stem}-{n}.psalive");
        return path;
    }

    private void OnRecordingFault(LiveRecordingWriter writer, Exception ex)
    {
        if (ReferenceEquals(Volatile.Read(ref _writer), writer)) _ = StopRecordingAsync(null);
        StatusText = $"Recording stopped: {ex.Message}";
    }

    private async Task StopRecordingAsync(string? status)
    {
        var writer = Interlocked.Exchange(ref _writer, null);
        IsRecording = false;
        if (writer is null) return;
        try { await writer.DisposeAsync(); }
        catch (Exception ex) { status = $"Recording stopped: {ex.Message}"; }
        if (status is not null) StatusText = status;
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
        else Replay.Dispose();
        var rows = file.Header.Readings.Select(h =>
        {
            var def = _catalog.Find(h.Id);
            return new LiveReadingRowViewModel(h.Id, h.Name, h.Units, def is null ? "" : ModuleName(def.ModuleId),
                h.Verified, h.Checked || _settings.IsChecked(h.Id), def, historyWindow: null);
        }).ToList();
        SetRows(rows);
        Replay = new ReplayViewModel(path, file, rows, _clock, _dispatch);
        StatusText = $"Replaying {Replay.FileName}" + (file.WasTruncated ? " (the last line was cut off)" : "");
    }

    [RelayCommand]
    private void CloseReplay()
    {
        if (Replay is null) return;
        Replay.Dispose();
        Replay = null;
        SetRows(_liveRows ?? new List<LiveReadingRowViewModel>());
        _liveRows = null;
        StatusText = "";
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
