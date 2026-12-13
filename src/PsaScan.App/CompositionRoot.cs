using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Elm327;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Presentation;
using PsaScan.Presentation.LiveData;
using PsaScan.Presentation.Settings;

namespace PsaScan.App;

/// <summary>Loads the data files and builds the view-models. Has no UI types, so tests can call it directly.</summary>
public static class CompositionRoot
{
    /// <summary>The only vehicle with live readings today; the demo simulator answers as this car.</summary>
    private const string DemoVehicleFolder = "citroen-c4-picasso-b78";

    public const string DefaultWiFiHost = "192.168.0.10";

    /// <summary>How long the demo takes per live-data answer: about a real ELM327's pace (20-40 readings/s).</summary>
    public static readonly TimeSpan DemoLatency = TimeSpan.FromMilliseconds(50);

    /// <summary>The per-user folder for settings and recordings: <c>%APPDATA%\PSA Scan</c> (or the OS equivalent).</summary>
    public static string DefaultUserFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PSA Scan");

    /// <summary>Where recordings go inside a user folder.</summary>
    public static string RecordingsFolder(string userFolder) => Path.Combine(userFolder, "recordings");

    /// <summary>Builds the shell view-model. Throws if the data files cannot be loaded.</summary>
    /// <param name="userFolder">Settings (settings.json) and recordings/ go here; default <see cref="DefaultUserFolder"/>. Tests pass a temp folder.</param>
    /// <param name="pickRecording">Asks for a .psalive file to replay; default: none (returns null).</param>
    /// <param name="askRecordingName">The name box shown when a recording stops (gets the suggestion; null = Cancel,
    /// which keeps the suggestion); default: the suggestion, without asking.</param>
    /// <param name="pickTrafficLog">Picks a saved log for offline identification evidence.</param>
    public static ShellViewModel Build(
        string dataRoot,
        IFileSaver saver,
        Func<string, Task<bool>> confirm,
        Action<Action> dispatch,
        Func<IEnumerable<string>> listPorts,
        Func<ConnectionSettings, IDiagnosticChannel>? channelFactory = null,
        string? userFolder = null,
        Func<Task<string?>>? pickRecording = null,
        Func<string, Task<string?>>? askRecordingName = null,
        Func<Task<string?>>? pickTrafficLog = null)
    {
        var database = VehicleDatabase.LoadFrom(dataRoot);
        var catalog = DtcCatalog.LoadFolder(Path.Combine(dataRoot, "dtc"));
        var docsRules = DocsSearchRules.Load(Path.Combine(dataRoot, "docs", "search-rules.json"));
        var liveVehicle = Path.Combine(dataRoot, "vehicles", DemoVehicleFolder);
        var readings = ReadingCatalog.Load(dataRoot, liveVehicle);

        var log = new TrafficLog();
        var user = userFolder ?? DefaultUserFolder;
        var createChannel = channelFactory ?? DefaultChannelFactory(dataRoot, readings);
        var ecuCapture = new EcuCaptureOptions(Path.Combine(user, "ecu-captures"), (s, target) => s.Kind switch
        {
            AdapterKind.Serial => createChannel(s),
            AdapterKind.Simulator => new SimulatorChannel(TrafficLog.FromJson(
                File.ReadAllText(Path.Combine(dataRoot, "recordings", $"{target.Id}-identification-demo.json")))),
            _ => throw new InvalidOperationException("ECU capture requires the simulator or a serial adapter.")
        }, confirm);
        var connection = new ConnectionViewModel(database, log, createChannel, listPorts, ecuCapture)
        {
            Host = DefaultWiFiHost,
        };
        var settings = new UserSettingsStore(user);
        var faults = new FaultsViewModel(connection, catalog, saver, confirm, dispatch, docsRules, settings, readings);
        var logVm = new LogViewModel(log, saver, dispatch, pickTrafficLog);
        var docs = new DocsViewModel(connection);

        var live = new LiveDataViewModel(connection, readings, settings,
            LivePresets.Load(Path.Combine(liveVehicle, "live-presets.json")), EcuSupplierMap.Load(liveVehicle),
            RecordingsFolder(user), saver, pickRecording ?? (() => Task.FromResult<string?>(null)),
            askRecordingName ?? (suggestion => Task.FromResult<string?>(suggestion)),
            dispatch);
        return new ShellViewModel(connection, faults, logVm, docs, live);
    }

    /// <summary>Serial and Wi-Fi adapters talk ELM327; the simulator replays the demo recording.</summary>
    public static Func<ConnectionSettings, IDiagnosticChannel> DefaultChannelFactory(string dataRoot) =>
        DefaultChannelFactory(dataRoot, ReadingCatalog.Load(dataRoot, Path.Combine(dataRoot, "vehicles", DemoVehicleFolder)));

    /// <summary>As above, with the live reading catalog already loaded (shared with the Live data page).</summary>
    public static Func<ConnectionSettings, IDiagnosticChannel> DefaultChannelFactory(string dataRoot, ReadingCatalog readings) => s => s.Kind switch
    {
        AdapterKind.Serial => new Elm327Channel(new SerialByteStream(
            string.IsNullOrWhiteSpace(s.PortName) ? throw new InvalidOperationException("Pick a serial port first.") : s.PortName,
            s.BaudRate)),
        AdapterKind.WiFi => new Elm327Channel(new TcpByteStream(
            string.IsNullOrWhiteSpace(s.Host) ? throw new InvalidOperationException("Enter the adapter's address first.") : s.Host,
            s.Port)),
        AdapterKind.Simulator => new LiveSimulatorChannel(
            new SimulatorChannel(TrafficLog.FromJson(
                File.ReadAllText(Path.Combine(dataRoot, "recordings", "b78-demo.json")))),
            readings, latency: DemoLatency),
        _ => throw new InvalidOperationException($"Unknown adapter type {s.Kind}."),
    };
}
