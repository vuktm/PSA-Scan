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

    private readonly ConnectionViewModel _connection;
    private readonly DtcCatalog _catalog;
    private readonly IFileSaver _saver;
    private readonly Func<string, Task<bool>> _confirm;
    private readonly Action<Action> _dispatch;
    private readonly DocsSearchRules _docsRules;
    private readonly UserSettingsStore? _settings;
    private readonly ReadingCatalog? _readings;
    private readonly Dictionary<string, ModuleScanResult> _results = new();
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
                Modules.FirstOrDefault(m => m.Module.Id == r.Module.Id)?.Update(r);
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
                _connection.Channel?.Description ?? "Unknown", DateTimeOffset.Now, ordered, CheckedReadings());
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
}
