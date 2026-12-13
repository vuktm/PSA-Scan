using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;
using PsaScan.Presentation.Settings;

namespace PsaScan.Presentation.LiveData;

/// <summary>
/// The Live data page: picks readings (presets / Add readings), polls them with <see cref="LivePoller"/>, shows
/// values coalesced to one UI update per 200 ms, records to <c>.psalive</c> and replays recordings into the same table.
/// </summary>
public sealed partial class LiveDataViewModel : ObservableObject
{
    public const int MaxGraphed = 4;
    private const string EngineModule = "engine";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(1000);
    private static readonly string AppVersion =
        typeof(LiveDataViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(LiveDataViewModel).Assembly.GetName().Version?.ToString() ?? "unknown";

    private readonly ConnectionViewModel _connection;
    private readonly ReadingCatalog _catalog;
    private readonly UserSettingsStore _settings;
    private readonly LivePresets _presets;
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _suppliers;
    private readonly string _recordingsFolder;
    private readonly IFileSaver _saver;
    private readonly Func<Task<string?>> _pickRecording;
    private readonly Func<string, Task<string?>> _askRecordingName;
    private readonly Action<Action> _dispatch;
    private readonly TimeProvider _clock;
    private readonly Func<string, Stream>? _openRecordingFile;
    private readonly TimeSpan _timeout = DefaultTimeout;
    private readonly Dictionary<string, LiveReadingRowViewModel> _rowById = new(StringComparer.Ordinal);

    private LiveSampleBuffer _buffer = new();
    private LivePoller? _poller;
    private ConnectionViewModel.OperationScope? _scope;
    private CancellationTokenSource? _cts;
    private Task? _run;
    private List<LiveReadingRowViewModel> _polled = new();
    private HashSet<byte>? _pidSupport;
    private IDiagnosticChannel? _pidChannel;
    private LiveRecordingWriter? _writer;
    private DateTimeOffset _recordingStart;
    private string? _lastRecordingPath;
    private List<LiveReadingRowViewModel>? _liveRows;
    private string? _lastPreset;
    private HashSet<string>? _presetRowIds;

    /// <param name="recordingsFolder">Where recordings go; created when the first recording starts.</param>
    /// <param name="pickRecording">Asks the user for a <c>.psalive</c> file to replay; null = cancelled.</param>
    /// <param name="askRecordingName">Asks for the recording's name, given the suggestion; null (Cancel) keeps the suggestion.</param>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    /// <param name="openRecordingFile">Opens the stream for a new recording (tests); default creates the file.</param>
    public LiveDataViewModel(
        ConnectionViewModel connection, ReadingCatalog catalog, UserSettingsStore settings, LivePresets presets,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> suppliers, string recordingsFolder,
        IFileSaver saver, Func<Task<string?>> pickRecording, Func<string, Task<string?>> askRecordingName, Action<Action> dispatch,
        TimeProvider? clock = null, Func<string, Stream>? openRecordingFile = null)
    {
        _connection = connection;
        _catalog = catalog;
        _settings = settings;
        _presets = presets;
        _suppliers = suppliers;
        _recordingsFolder = recordingsFolder;
        _saver = saver;
        _pickRecording = pickRecording;
        _askRecordingName = askRecordingName;
        _dispatch = dispatch;
        _clock = clock ?? TimeProvider.System;
        _openRecordingFile = openRecordingFile;
        _connection.PropertyChanged += OnConnectionChanged;
        autoRecordOnFault = _autoRecordOn = settings.AutoRecordOnFault;
        // Settings I/O never stops the app: a problem is told once in the status line, the settings stay in memory.
        statusText = settings.TakeStartupProblem() ?? "";
        settings.SaveFailed += (_, message) => OnUi(() => StatusText = message);
        InjectorBalance = new InjectorBalanceViewModel(Rows, InjectorBalanceIds);
    }

    /// <summary>The injector balance panel: reads the rows' current values, live or in replay.</summary>
    public InjectorBalanceViewModel InjectorBalance { get; }

    /// <summary>The four ids for the engine model; with no model known (a replay opened before connecting), the entry whose rows are all here.</summary>
    private IReadOnlyList<string>? InjectorBalanceIds()
    {
        if (EngineModel is not null) return _presets.InjectorBalanceIds(EngineModel);
        return _presets.AllInjectorBalanceIds.FirstOrDefault(ids => ids.All(_rowById.ContainsKey));
    }

    partial void OnEngineModelChanged(string? value) => InjectorBalance?.Refresh();

    public ObservableCollection<LiveReadingRowViewModel> Rows { get; } = new();
    public ObservableCollection<LiveReadingRowViewModel> GraphedRows { get; } = new();
    public IReadOnlyList<string> PresetNames => _presets.Names;

    [ObservableProperty] private bool isRunning;
    /// <summary>The poller is actually running (not just starting up): recording is possible only then.</summary>
    [ObservableProperty] private bool isPolling;
    /// <summary>A recording is being ended (name box, closing, renaming): Record is off until that is done.</summary>
    [ObservableProperty] private bool isEndingRecording;
    [ObservableProperty] private bool isRecording;
    [ObservableProperty] private TimeSpan recordingElapsed;
    [ObservableProperty] private double readingsPerSecond;
    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private string? engineModel;
    [ObservableProperty] private IReadOnlyList<string> modelChoices = Array.Empty<string>();
    [ObservableProperty] private bool needsModelChoice;
    [ObservableProperty] private ReplayViewModel? replay;
    /// <summary>The replay is compared with a second recording: the table shows the A / B / B−A columns.</summary>
    [ObservableProperty] private bool isComparing;

    partial void OnIsRunningChanged(bool value)
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsPollingChanged(bool value) => ToggleRecordCommand.NotifyCanExecuteChanged();

    partial void OnIsEndingRecordingChanged(bool value) => ToggleRecordCommand.NotifyCanExecuteChanged();

    partial void OnIsRecordingChanged(bool value)
    {
        MarkCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    partial void OnReplayChanged(ReplayViewModel? value) => ExportCsvCommand.NotifyCanExecuteChanged();

    private void OnConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.Channel) && _connection.Channel is not null)
        {
            // A new connection (maybe another car): support and model are asked again unless stored for its VIN.
            _pidSupport = null;
            _pidChannel = null;
            IsAutoRecordAvailable = true; // asked again with the support check
            AutoRecordToolTip = AutoRecordTip;
            NeedsModelChoice = false;
            EngineModel = _connection.Vin is { } vin ? _settings.ModelFor(vin, EngineModule) : null;
        }
        StartCommand.NotifyCanExecuteChanged();
    }

    // ---- rows ---------------------------------------------------------------------------------------------

    private string ModuleName(string moduleId) =>
        (_connection.SelectedVehicle?.Modules.FirstOrDefault(m => m.Id == moduleId)
         ?? _connection.Vehicles.SelectMany(v => v.Modules).FirstOrDefault(m => m.Id == moduleId))?.Name ?? moduleId;

    private LiveReadingRowViewModel NewRow(ReadingDefinition d) =>
        new(d.Id, d.Name, d.Params.Count > 0 ? d.Params[0].Units : null, ModuleName(d.ModuleId), d.Verified,
            _settings.IsChecked(d.Id), d, ReadingHistory.LiveWindow);

    private LiveReadingRowViewModel AddRow(ReadingDefinition d)
    {
        var row = NewRow(d);
        _rowById[row.Id] = row;
        Rows.Add(row);
        return row;
    }

    private void RemoveRowCore(LiveReadingRowViewModel row)
    {
        GraphedRows.Remove(row);
        if (_rowById.TryGetValue(row.Id, out var r) && ReferenceEquals(r, row)) _rowById.Remove(row.Id);
        Rows.Remove(row);
    }

    private void SetRows(IEnumerable<LiveReadingRowViewModel> rows)
    {
        ClearPreset();
        Rows.Clear();
        GraphedRows.Clear();
        _rowById.Clear();
        foreach (var r in rows)
        {
            _rowById[r.Id] = r;
            Rows.Add(r);
            if (r.IsGraphed) GraphedRows.Add(r);
        }
    }

    private string? ObdId(byte pid) =>
        _catalog.Standard.FirstOrDefault(s => s.Service == ReadingService.Obd01 && s.Identifier == pid)?.Id;

    private string? RailPressureId(HashSet<byte> support) =>
        ObdPidSupport.RailPressurePids.Where(support.Contains).Select(ObdId).FirstOrDefault(id => id is not null);

    [RelayCommand]
    private async Task ApplyPresetAsync(string? name)
    {
        if (name is null || !_presets.Contains(name)) { StatusText = $"There is no preset called {name}."; return; }
        if (Replay is not null) { StatusText = "Close the replay first."; return; }
        if (_presets.NeedsEngineModel(name) && EngineModel is null && !await FindModelForPresetAsync())
        {
            StatusText = $"Choose the engine ECU model for the {name} readings.";
            return;
        }
        var ids = _presets.IdsFor(name, EngineModel);
        if (ids.Count == 0) { StatusText = $"No {name} readings are known for the {EngineModel} engine ECU."; return; }

        ClearPreset();
        var added = 0;
        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var listed in ids)
        {
            var rail = listed == LivePresets.RailPressureId;
            var id = rail && _pidSupport is not null ? RailPressureId(_pidSupport) : listed;
            if (id is null || _catalog.Find(id) is not { } def) continue;
            produced.Add(id);
            if (_rowById.ContainsKey(id)) continue;
            AddRow(def).FromRailPreset = rail && _pidSupport is null;
            added++;
        }
        _lastPreset = name;
        _presetRowIds = produced; // the rows count as "the preset" only while they are exactly this set
        StatusText = IsRunning && added > 0 ? "Press Stop, then Start, to read the new readings." : $"{name}: {added} reading(s) added.";
    }

    /// <summary>Builds the Add readings dialog for the selected car (engine: standard readings first).</summary>
    public AddReadingsViewModel CreateAddReadings() =>
        AddReadingsViewModel.Build(_connection.SelectedVehicle, _catalog, EngineModel, _settings.IsChecked, _rowById.ContainsKey);

    /// <summary>Adds the readings picked in the Add readings dialog.</summary>
    public void AddReadings(IEnumerable<string> ids)
    {
        if (Replay is not null) { StatusText = "Close the replay first."; return; }
        ClearPreset();
        var added = 0;
        foreach (var id in ids)
        {
            if (_rowById.ContainsKey(id) || _catalog.Find(id) is not { } def) continue;
            AddRow(def);
            added++;
        }
        StatusText = IsRunning && added > 0 ? "Press Stop, then Start, to read the new readings." : $"{added} reading(s) added.";
    }

    [RelayCommand]
    private void RemoveRow(LiveReadingRowViewModel? row)
    {
        if (row is null) return;
        ClearPreset();
        RemoveRowCore(row);
    }

    // ---- recording names ----------------------------------------------------------------------------------

    private void ClearPreset()
    {
        _lastPreset = null;
        _presetRowIds = null;
    }

    /// <summary>The system (not the user) swapped or dropped a row: keeps "preset applied last and unchanged" true.</summary>
    private void PresetRowReplaced(string oldId, string? newId)
    {
        if (_presetRowIds is null) return;
        _presetRowIds.Remove(oldId);
        if (newId is not null) _presetRowIds.Add(newId);
    }

    /// <summary>
    /// The name offered when a recording ends: <c>&lt;car&gt; – &lt;what&gt;</c>. What = the preset ("DPF check",
    /// "Basics") while the rows still are exactly what it applied last, else the first reading plus " + N more".
    /// </summary>
    public string SuggestedRecordingName => SuggestName(Rows);

    private string SuggestName(IReadOnlyList<LiveReadingRowViewModel> recorded)
    {
        string what;
        if (_lastPreset is { } preset && _presetRowIds is { } ids && ids.SetEquals(Rows.Select(r => r.Id)))
            what = preset == "Basics" ? "Basics" : preset + " check";
        else if (recorded.Count == 0) what = "Live data";
        else what = recorded.Count == 1 ? recorded[0].Name : $"{recorded[0].Name} + {recorded.Count - 1} more";
        var car = _connection.SelectedVehicle?.DisplayShortName;
        return car is null ? what : $"{car} – {what}";
    }

    [RelayCommand]
    private void ToggleChecked(LiveReadingRowViewModel? row)
    {
        if (row is null) return;
        row.IsChecked = !row.IsChecked;
        _settings.SetChecked(row.Id, row.IsChecked);
    }

    [RelayCommand]
    private void ToggleGraph(LiveReadingRowViewModel? row)
    {
        if (row is null) return;
        if (row.IsGraphed)
        {
            row.IsGraphed = false;
            GraphedRows.Remove(row);
            return;
        }
        if (GraphedRows.Count >= MaxGraphed)
        {
            StatusText = $"The graph shows up to {MaxGraphed} readings – untick one first.";
            return;
        }
        row.IsGraphed = true;
        GraphedRows.Add(row);
    }

    // ---- engine model -------------------------------------------------------------------------------------

    [RelayCommand]
    private void ChooseModel(string? model)
    {
        if (model is null || !_catalog.ModelsFor(EngineModule).Contains(model)) return;
        EngineModel = model;
        NeedsModelChoice = false;
        StatusText = $"Engine ECU: {model}"; // before saving: a failed save's message replaces it
        if (_connection.Vin is { } vin) _settings.SetModel(vin, EngineModule, model);
    }

    /// <summary>Known, stored for the VIN, detected, or (false) the picker is shown.</summary>
    private async Task<bool> EnsureEngineModelAsync(IDiagnosticChannel? ch, VehicleProfile? vehicle, CancellationToken ct)
    {
        if (EngineModel is not null) return true;
        var choices = _catalog.ModelsFor(EngineModule);
        if (choices.Count == 0) return true;
        var module = vehicle?.Modules.FirstOrDefault(m => m.Id == EngineModule);
        string? model = choices.Count == 1 ? choices[0] : null;
        if (model is null && ch is not null && module is not null)
        {
            StatusText = "Finding out which engine ECU the car has…";
            var map = _suppliers.TryGetValue(EngineModule, out var s) ? s : new Dictionary<string, string>();
            model = await EngineModelDetector.DetectAsync(ch, module, _catalog, map, _timeout, ct);
            ct.ThrowIfCancellationRequested(); // stopped meanwhile: do not store the model or touch the status
        }
        if (model is null)
        {
            ModelChoices = choices;
            NeedsModelChoice = true;
            return false;
        }
        ChooseModel(model);
        return true;
    }

    private async Task<bool> FindModelForPresetAsync()
    {
        var ch = _connection.Channel;
        var vehicle = _connection.SelectedVehicle;
        if (ch is null || vehicle is null || IsRunning || _connection.IsOperationRunning)
            return await EnsureEngineModelAsync(null, vehicle, CancellationToken.None);

        var scope = _connection.BeginOperation();
        var lost = false;
        try { return await EnsureEngineModelAsync(ch, vehicle, scope.Token); }
        catch (AdapterDisconnectedException) { lost = true; return false; }
        catch (OperationCanceledException) { return false; }
        finally
        {
            scope.Dispose();
            if (lost) await AdapterLostAsync();
        }
    }

    private async Task AdapterLostAsync()
    {
        await _connection.MarkAdapterLostAsync();
        StatusText = "Adapter disconnected";
    }
}
