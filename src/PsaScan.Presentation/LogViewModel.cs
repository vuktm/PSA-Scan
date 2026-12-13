using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.Logging;
using PsaScan.Core.Reports;

namespace PsaScan.Presentation;

public partial class LogViewModel : ObservableObject, IDisposable
{
    private readonly TrafficLog _log;
    private readonly IFileSaver _saver;
    private readonly Action<Action> _dispatch;
    private readonly Func<Task<string?>>? _pickLog;
    private bool _disposed;

    public LogViewModel(TrafficLog log, IFileSaver saver, Action<Action> dispatch, Func<Task<string?>>? pickLog = null)
    {
        _log = log;
        _saver = saver;
        _dispatch = dispatch;
        _pickLog = pickLog;
        _log.EntryAdded += OnEntryAdded;
        foreach (var e in log.Entries) Entries.Add(e);
    }

    public ObservableCollection<TrafficEntry> Entries { get; } = new();

    private void OnEntryAdded(TrafficEntry entry) => _dispatch(() =>
    {
        if (!_disposed) Entries.Add(entry);
    });

    [ObservableProperty] private string status = "";

    [RelayCommand]
    private async Task SaveAsync()
    {
        try
        {
            var name = $"psa-scan-log-{DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.json";
            Status = await _saver.SaveTextAsync(name, _log.ToJson()) ? "Log saved" : "Log not saved";
        }
        catch (Exception ex)
        {
            Status = $"Could not save the log: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanExportIdentification))]
    private async Task ExportIdentificationAsync()
    {
        if (_pickLog is null) return;
        try
        {
            var path = await _pickLog();
            if (path is null) return;
            var log = TrafficLog.FromJson(await File.ReadAllTextAsync(path));
            var name = $"psa-ecu-identification-{DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.json";
            var saved = await _saver.SaveTextAsync(name, EcuIdentificationReport.Write(log));
            Status = saved ? "ECU identification report saved" : "ECU identification report not saved";
        }
        catch (Exception ex)
        {
            Status = $"Could not export ECU identification: {ex.Message}";
        }
    }

    private bool CanExportIdentification() => _pickLog is not null;

    public void Dispose()
    {
        _disposed = true;
        _log.EntryAdded -= OnEntryAdded;
    }
}
