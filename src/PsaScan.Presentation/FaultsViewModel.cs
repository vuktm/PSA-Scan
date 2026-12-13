using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Reports;
using PsaScan.Core.Scanning;
using PsaScan.Core.Transport;
using PsaScan.Presentation.Settings;

namespace PsaScan.Presentation;

public partial class FaultsViewModel : ObservableObject
{
    private const string ClearHint = "Codes come back if the fault is still there.";
    internal const string EngineModule = "engine";
    private const string ChooseEngineFirst = "Choose engine type in Live data first";
    private const string SnapshotReadTip =
        "Read the values the engine stored when this fault appeared (read-only; not yet checked against a dealer tool)";
    private const string NoSnapshotData = "No snapshot data for this engine type";
    private const string SnapshotHeading = "Snapshot (stored when the fault appeared)";
    private const string NoSnapshot = "No snapshot (none stored or no answer)";

    private readonly ConnectionViewModel _connection;
    private readonly DtcCatalog _catalog;
    private readonly IFileSaver _saver;
    private readonly Func<string, Task<bool>> _confirm;
    private readonly Action<Action> _dispatch;
    private readonly DocsSearchRules _docsRules;
    private readonly UserSettingsStore? _settings;
    private readonly ReadingCatalog? _readings;
    private readonly Dictionary<string, ModuleScanResult> _results = new();
    private readonly Dictionary<(string ModuleId, string RawHex), ReportSnapshot> _snapshots = new();
    private ConnectionViewModel.OperationScope? _scope;
    private FaultScanner? _scanner;
    private IDiagnosticChannel? _scannerChannel;

    public FaultsViewModel(
        ConnectionViewModel connection,
        DtcCatalog catalog,
        IFileSaver saver,
        Func<string, Task<bool>> confirm,
        Action<Action> dispatch,
        DocsSearchRules? docsRules = null,
        UserSettingsStore? settings = null,
        ReadingCatalog? readings = null)
    {
        _settings = settings;
        _readings = readings;
        _docsRules = docsRules ?? DocsSearchRules.Empty;
        _connection = connection;
        _catalog = catalog;
        _saver = saver;
        _confirm = confirm;
        _dispatch = dispatch;
        _connection.PropertyChanged += OnConnectionChanged;
        if (_settings is not null) _settings.ModelChanged += (_, _) => _dispatch(() =>
        {
            RefreshSnapshotTips();
            ShowSnapshotCommand.NotifyCanExecuteChanged();
        });
    }

    public ObservableCollection<ModuleRowViewModel> Modules { get; } = new();

    /// <summary>Raised when a fault code is clicked, to show its workshop documents.</summary>
    public event EventHandler<DocsLookup>? DocsRequested;

    private void RequestDocs(ModuleRowViewModel row, ScannedFault fault) =>
        DocsRequested?.Invoke(this, new DocsLookup(fault.Dtc.Code, fault.Description, row.Name,
            _docsRules.For(fault.Description, row.Module)));

    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string status = "";

    partial void OnIsBusyChanged(bool value) => NotifyCommands();

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ConnectionViewModel.SelectedVehicle):
            case nameof(ConnectionViewModel.Channel):
                ResetRows();
                break;
        }
        NotifyCommands();
    }

    private void ResetRows()
    {
        _results.Clear();
        _snapshots.Clear();
        Modules.Clear();
        if (_connection.SelectedVehicle is { } v)
            foreach (var m in v.Modules) Modules.Add(new ModuleRowViewModel(m, RequestDocs));
    }

    private void NotifyCommands()
    {
        ScanAllCommand.NotifyCanExecuteChanged();
        ClearSelectedCommand.NotifyCanExecuteChanged();
        ClearAllCommand.NotifyCanExecuteChanged();
        SaveReportCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ShowSnapshotCommand.NotifyCanExecuteChanged();
    }

    private bool CanScan() => !IsBusy && !_connection.IsOperationRunning && _connection.IsConnected
        && _connection.Channel is not null && _connection.SelectedVehicle is not null;
    private bool CanSave() => !IsBusy && _results.Count > 0;

    /// <summary>One scanner per connection so its protocol cache lives as long as the connection.</summary>
    private FaultScanner Scanner()
    {
        var ch = _connection.Channel!;
        if (_scanner is null || !ReferenceEquals(_scannerChannel, ch))
        {
            _scanner = new FaultScanner(ch, _catalog, TimeSpan.FromMilliseconds(1000));
            _scannerChannel = ch;
        }
        return _scanner;
    }

    private sealed class DispatchProgress : IProgress<ModuleScanResult>
    {
        private readonly Action<ModuleScanResult> _apply;
        public DispatchProgress(Action<ModuleScanResult> apply) => _apply = apply;
        public void Report(ModuleScanResult value) => _apply(value);
    }

    private async Task RunAsync(Func<FaultScanner, VehicleProfile, IProgress<ModuleScanResult>, CancellationToken, Task> work, string doneText)
    {
        ConnectionViewModel.OperationScope? scope = null;
        var raw = _connection.RawChannel;
        try
        {
            var vehicle = _connection.SelectedVehicle ?? throw new InvalidOperationException("No car is selected.");
            var channel = _connection.Channel ?? throw new InvalidOperationException("Not connected.");
            var scanner = Scanner();
            scope = _scope = _connection.BeginOperation();
            IsBusy = true;

            // Results from a connection or car that is no longer current are dropped.
            void Apply(ModuleScanResult r) => _dispatch(() =>
            {
                if (!ReferenceEquals(_connection.Channel, channel) || !ReferenceEquals(_connection.SelectedVehicle, vehicle)) return;
                _results[r.Module.Id] = r;
                foreach (var key in _snapshots.Keys.Where(k => k.ModuleId == r.Module.Id).ToList()) _snapshots.Remove(key);
                Modules.FirstOrDefault(m => m.Module.Id == r.Module.Id)?.Update(r);
                RefreshSnapshotTips();
                ShowSnapshotCommand.NotifyCanExecuteChanged();
                SaveReportCommand.NotifyCanExecuteChanged();
            });

            await work(scanner, vehicle, new DispatchProgress(Apply), scope.Token);
            var withFaults = _results.Values.Count(r => r.Faults.Count > 0);
            Status = $"{doneText} – {withFaults} module(s) with faults";
        }
        catch (OperationCanceledException)
        {
            Status = "Cancelled";
        }
        catch (Exception ex)
        {
            Status = $"Something went wrong: {ex.Message}";
        }
        finally
        {
            _scope = null;
            IsBusy = false;
            scope?.Dispose();
        }

        if (raw is { IsOpen: false } && ReferenceEquals(_connection.RawChannel, raw))
        {
            await _connection.MarkAdapterLostAsync();
            Status = "Scan stopped – adapter disconnected";
        }
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAllAsync()
    {
        foreach (var row in Modules) row.Reset();
        _results.Clear();
        Status = "Scanning…";
        await RunAsync(async (s, v, p, ct) => await s.ScanAsync(v, p, ct), "Scan finished");
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ClearSelectedAsync()
    {
        var selected = Modules.Where(m => m.IsSelected).ToList();
        if (selected.Count == 0)
        {
            Status = "Tick at least one module first.";
            return;
        }
        var who = string.Join(", ", selected.Select(m => m.Name));
        if (!await _confirm($"Clear fault codes from {who}? {ClearHint}"))
        {
            Status = "Nothing was cleared.";
            return;
        }
        Status = "Clearing…";
        await RunAsync(async (s, v, p, ct) =>
        {
            foreach (var row in selected)
                p.Report(await s.ClearAndRescanAsync(row.Module, ct));
        }, "Cleared and rescanned");
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ClearAllAsync()
    {
        if (!await _confirm($"Clear fault codes from all modules? {ClearHint}"))
        {
            Status = "Nothing was cleared.";
            return;
        }
        Status = "Clearing…";
        await RunAsync(async (s, v, p, ct) => await s.ClearAllAndRescanAsync(v, p, ct), "Cleared and rescanned");
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveReportAsync()
    {
        var vehicle = _connection.SelectedVehicle;
        if (vehicle is null) return;
        IsBusy = true;
        try
        {
            var ordered = vehicle.Modules
                .Where(m => _results.ContainsKey(m.Id)).Select(m => _results[m.Id]).ToList();
            var text = ScanReportWriter.ToText(_connection.Vin, vehicle.Name,
                _connection.Channel?.Description ?? "Unknown", DateTimeOffset.Now, ordered, CheckedReadings(),
                _snapshots.Values.ToList());
            var name = $"psa-scan-report-{DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.txt";
            Status = await _saver.SaveTextAsync(name, text) ? "Report saved" : "Report not saved";
        }
        catch (Exception ex)
        {
            Status = $"Could not save the report: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private IReadOnlyList<CheckedReading> CheckedReadings()
    {
        if (_settings is null || _readings is null) return Array.Empty<CheckedReading>();
        return _settings.CheckedReadings
            .Select(id => _readings.Find(id))
            .Where(d => d is not null)
            .OrderBy(d => d!.Id, StringComparer.Ordinal)
            .Select(d => new CheckedReading(d!.Id, d.Name, d.EcuModel))
            .ToList();
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _scope?.Cancel();

    // ---- fault snapshots (freeze frame) -------------------------------------------------------------------

    /// <summary>Engine model stored for this car's VIN (chosen or detected on the Live data page), or the only one there is.</summary>
    private string? EngineModel()
    {
        if (_readings is null) return null;
        var models = _readings.ModelsFor(EngineModule);
        if (models.Count == 1) return models[0];
        return _settings is not null && _connection.Vin is { } vin ? _settings.ModelFor(vin, EngineModule) : null;
    }

    private SnapshotRecord? SnapshotRecordFor(string? model) =>
        model is null || _readings is null ? null : _readings.Snapshots(EngineModule, model).FirstOrDefault();

    private void RefreshSnapshotTips()
    {
        var model = EngineModel();
        var tip = model is null ? ChooseEngineFirst : SnapshotRecordFor(model) is null ? NoSnapshotData : SnapshotReadTip;
        foreach (var row in Modules.Where(m => m.Module.Id == EngineModule).SelectMany(m => m.FaultRows))
            row.SnapshotTip = tip;
    }

    /// <summary>The two code bytes the KWP/UDS fault list gave (first two raw bytes).</summary>
    private static ushort? RawCode(ScannedFault f)
    {
        var parts = f.Dtc.RawHex.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
               && byte.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hi)
               && byte.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lo)
            ? (ushort)((hi << 8) | lo)
            : null;
    }

    private bool CanShowSnapshot(FaultRowViewModel? row) =>
        row is { IsEngineFault: true } && CanScan() && SnapshotRecordFor(EngineModel()) is not null
        && RawCode(row.Fault) is not null && Modules.Any(m => ReferenceEquals(m, row.Module));

    /// <summary>Reads the engine's snapshot for one fault (read-only; on demand only, never during a scan).</summary>
    [RelayCommand(CanExecute = nameof(CanShowSnapshot))]
    private async Task ShowSnapshotAsync(FaultRowViewModel? row)
    {
        if (row is null || !CanShowSnapshot(row)) return;
        var rec = SnapshotRecordFor(EngineModel())!;
        var code = RawCode(row.Fault)!.Value;
        var channel = _connection.Channel!;
        var raw = _connection.RawChannel;
        var module = row.Module.Module;
        var lost = false;
        var scope = _scope = _connection.BeginOperation();
        IsBusy = true;
        row.ShowSnapshot(Array.Empty<SnapshotValueRow>(), "Reading snapshot…");
        Status = $"Reading the snapshot for {row.Fault.Dtc.Code}…";
        try
        {
            var snap = await FaultSnapshotReader.ReadAsync(channel, module, rec, code, TimeSpan.FromMilliseconds(1000), scope.Token);
            var lines = snap is null
                ? new List<SnapshotLine>()
                : rec.Params.Skip(1).Zip(snap.Values)
                    .Select(x => new SnapshotLine(x.First.DisplayName, ValueText(x.Second))).ToList();
            _dispatch(() =>
            {
                if (!ReferenceEquals(_connection.Channel, channel)) return;
                row.ShowSnapshot(lines.Select(l => new SnapshotValueRow(l.Name, l.Value)), snap is null ? NoSnapshot : SnapshotHeading);
                _snapshots[(module.Id, row.Fault.Dtc.RawHex)] = new ReportSnapshot(module.Id, row.Fault.Dtc.RawHex, lines);
                Status = snap is null ? $"{row.Fault.Dtc.Code}: no snapshot stored" : $"{row.Fault.Dtc.Code}: snapshot read";
            });
        }
        catch (AdapterDisconnectedException)
        {
            lost = true;
            row.ShowSnapshot(Array.Empty<SnapshotValueRow>(), "");
        }
        catch (OperationCanceledException)
        {
            row.ShowSnapshot(Array.Empty<SnapshotValueRow>(), "");
            Status = "Cancelled";
        }
        catch (Exception ex)
        {
            row.ShowSnapshot(Array.Empty<SnapshotValueRow>(), "");
            Status = $"Something went wrong: {ex.Message}";
        }
        finally
        {
            _scope = null;
            IsBusy = false;
            scope.Dispose();
        }

        if ((lost || raw is { IsOpen: false }) && ReferenceEquals(_connection.RawChannel, raw))
        {
            await _connection.MarkAdapterLostAsync();
            Status = "Snapshot not read – adapter disconnected";
        }
    }

    private static string ValueText(DecodedValue v)
    {
        var text = LiveData.LiveReadingRowViewModel.Format(v);
        return v.Status == ValueStatus.Ok && v.Text is null && !string.IsNullOrEmpty(v.Units) ? $"{text} {v.Units}" : text;
    }
}
