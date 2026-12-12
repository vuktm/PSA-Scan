using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Elm327;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Presentation;

namespace PsaScan.App;

/// <summary>Loads the data files and builds the view-models. Has no UI types, so tests can call it directly.</summary>
public static class CompositionRoot
{
    /// <summary>The only vehicle with live readings today; the demo simulator answers as this car.</summary>
    private const string DemoVehicleFolder = "citroen-c4-picasso-b78";

    public const string DefaultWiFiHost = "192.168.0.10";

    /// <summary>Builds the shell view-model. Throws if the data files cannot be loaded.</summary>
    public static ShellViewModel Build(
        string dataRoot,
        IFileSaver saver,
        Func<string, Task<bool>> confirm,
        Action<Action> dispatch,
        Func<IEnumerable<string>> listPorts,
        Func<ConnectionSettings, IDiagnosticChannel>? channelFactory = null)
    {
        var database = VehicleDatabase.LoadFrom(dataRoot);
        var catalog = DtcCatalog.LoadFolder(Path.Combine(dataRoot, "dtc"));
        var docsRules = DocsSearchRules.Load(Path.Combine(dataRoot, "docs", "search-rules.json"));

        var log = new TrafficLog();
        var connection = new ConnectionViewModel(database, log, channelFactory ?? DefaultChannelFactory(dataRoot), listPorts)
        {
            Host = DefaultWiFiHost,
        };
        var faults = new FaultsViewModel(connection, catalog, saver, confirm, dispatch, docsRules);
        var logVm = new LogViewModel(log, saver, dispatch);
        var docs = new DocsViewModel(connection);
        return new ShellViewModel(connection, faults, logVm, docs);
    }

    /// <summary>Serial and Wi-Fi adapters talk ELM327; the simulator replays the demo recording.</summary>
    public static Func<ConnectionSettings, IDiagnosticChannel> DefaultChannelFactory(string dataRoot) => s => s.Kind switch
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
            ReadingCatalog.Load(dataRoot, Path.Combine(dataRoot, "vehicles", DemoVehicleFolder))),
        _ => throw new InvalidOperationException($"Unknown adapter type {s.Kind}."),
    };
}
