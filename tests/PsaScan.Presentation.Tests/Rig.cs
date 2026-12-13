using System.Text;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Presentation;
using PsaScan.Presentation.LiveData;
using PsaScan.Presentation.Settings;

namespace PsaScan.Presentation.Tests;

public sealed class FakeFileSaver : IFileSaver
{
    public List<(string Name, string Content)> Saved { get; } = new();
    public Task<bool> SaveTextAsync(string suggestedFileName, string content)
    {
        Saved.Add((suggestedFileName, content));
        return Task.FromResult(true);
    }
}

/// <summary>Wraps a channel and holds every SendAsync until released.</summary>
public sealed class GateChannel : IDiagnosticChannel
{
    private readonly IDiagnosticChannel _inner;
    public volatile bool Hold;
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public GateChannel(IDiagnosticChannel inner) => _inner = inner;
    public string Description => _inner.Description;
    public bool IsOpen => _inner.IsOpen;
    public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
    public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
    {
        if (Hold) await Gate.Task.WaitAsync(ct);
        return await _inner.SendAsync(requestId, responseId, request, timeout, ct);
    }
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// Wraps a channel; once <see cref="DisconnectAfter"/> sends have gone through, every send throws
/// AdapterDisconnectedException and IsOpen turns false (like an unplugged adapter). <see cref="SendError"/>,
/// when set, is thrown by every send instead.
/// </summary>
public sealed class FlakyChannel : IDiagnosticChannel
{
    private readonly IDiagnosticChannel _inner;
    private int _sends;
    private bool _lost;
    public FlakyChannel(IDiagnosticChannel inner) => _inner = inner;
    public int DisconnectAfter { get; set; } = int.MaxValue;
    public Exception? SendError { get; set; }
    public string Description => _inner.Description;
    public bool IsOpen => !_lost && _inner.IsOpen;
    public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
    public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
    {
        if (SendError is not null) throw SendError;
        if (_lost || _sends++ >= DisconnectAfter)
        {
            _lost = true;
            throw new AdapterDisconnectedException("The adapter was unplugged.");
        }
        return _inner.SendAsync(requestId, responseId, request, timeout, ct);
    }
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>Byte-stream fake for an ELM327: answers the init sequence, NO DATA to everything, until <see cref="Unplug"/>.</summary>
public sealed class FakeElmStream : IByteStream
{
    private int _reads;
    public volatile bool Unplug;
    public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;
    public void DiscardPendingInput() { }
    public Task WriteAsync(string text, CancellationToken ct) =>
        Unplug ? throw new AdapterDisconnectedException("The adapter was unplugged.") : Task.CompletedTask;
    public Task<string> ReadUntilPromptAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (Unplug) throw new AdapterDisconnectedException("The adapter was unplugged.");
        var n = _reads++;
        return Task.FromResult(n == 0 ? "ELM327 v1.5\r" : n == 8 ? "ELM327 v1.5\r" : n < 8 ? "OK\r" : ReplyAfterInit(n));
    }
    // After init: 6 setup commands answer OK, then everything else answers NO DATA.
    private static string ReplyAfterInit(int n) => n <= 14 ? "OK\r" : "NO DATA\r";
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Everything a view-model test needs, wired with a simulator recording.</summary>
public sealed class Rig : IDisposable
{
    public const string Vin = "VF7SC9HD8FM000001";
    public static readonly string RealData = Path.Combine(AppContext.BaseDirectory, "data");

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "psa-vm-" + Guid.NewGuid().ToString("N"));
    public TrafficLog Log { get; } = new();
    public TrafficLog Recording { get; } = new();
    public FakeFileSaver Saver { get; } = new();
    public List<string> Confirms { get; } = new();
    public bool ConfirmAnswer { get; set; } = true;
    public Func<ConnectionSettings, IDiagnosticChannel>? WrapChannel { get; set; }
    public GateChannel? Gate { get; private set; }
    public VehicleDatabase Database { get; }
    public DtcCatalog Catalog { get; }
    public ConnectionViewModel Connection { get; }
    public FaultsViewModel Faults { get; }
    public LogViewModel LogVm { get; }

    // ---- live data -------------------------------------------------------------------------------------
    private static readonly Lazy<ReadingCatalog> SharedLiveCatalog = new(() => ReadingCatalog.Load(RealData, B78Folder));
    public static string B78Folder => Path.Combine(RealData, "vehicles", "citroen-c4-picasso-b78");
    public static ReadingCatalog LiveCatalog => SharedLiveCatalog.Value;
    public LiveDataViewModel LiveData { get; }
    public UserSettingsStore Settings { get; }
    public string SettingsFolder => Path.Combine(_temp, "settings");
    public string RecordingsFolder => Path.Combine(_temp, "recordings");
    /// <summary>What the live page's "Replay…" picker returns.</summary>
    public string? PickedRecording { get; set; }
    /// <summary>Suggestions the live page offered when asking for a recording name.</summary>
    public List<string> NameSuggestions { get; } = new();
    /// <summary>For each ask: was it made inside the view-model's dispatch (the "UI thread")?</summary>
    public List<bool> NameAskedInDispatch { get; } = new();
    /// <summary>When set, the name box waits for this task before answering.</summary>
    public Task? NameBoxGate { get; set; }
    [ThreadStatic] private static bool _inDispatch;
    /// <summary>True while the current thread runs work the live view-model dispatched (its "UI thread").</summary>
    public static bool InDispatch => _inDispatch;
    /// <summary>What the name box answers: null = Cancel. Default: accept the suggestion.</summary>
    public Func<string, string?> NameAnswer { get; set; } = s => s;
    /// <summary>Number of times the live view-model dispatched work to the "UI thread".</summary>
    public int LiveDispatches => Volatile.Read(ref _liveDispatches);
    private int _liveDispatches;

    /// <param name="live">Wrap the simulator in a LiveSimulatorChannel (moving values for 01/21/22 requests).</param>
    /// <param name="wrap">Wraps the (live) simulator channel, e.g. to hide PIDs or unplug the adapter.</param>
    public Rig(bool realDatabase = false, bool gated = false, Func<ConnectionSettings, IDiagnosticChannel>? factory = null,
        DocsSearchRules? rules = null, bool live = false, TimeProvider? clock = null,
        Func<IDiagnosticChannel, IDiagnosticChannel>? wrap = null, Func<string, Stream>? openRecordingFile = null)
    {
        Catalog = DtcCatalog.Load(Path.Combine(RealData, "dtc", "generic.json"));
        Database = realDatabase ? VehicleDatabase.LoadFrom(RealData) : BuildTestDatabase();
        AddExchange(0x7E0, 0x7E8, new byte[] { 0x09, 0x02 },
            new byte[] { 0x49, 0x02, 0x01 }.Concat(Encoding.ASCII.GetBytes(Vin)).ToArray());
        AddModule(0x752, 0x652, 0x01, 0x23, 0x00, 0x09);      // bsi: one fault
        AddModule(0x6AD, 0x68D);                              // abs: none
        AddExchange(0x752, 0x652, new byte[] { 0x14, 0xFF, 0xFF, 0xFF }, new byte[] { 0x54 });
        AddExchange(0x6AD, 0x68D, new byte[] { 0x14, 0xFF, 0xFF, 0xFF }, new byte[] { 0x54 });

        Func<ConnectionSettings, IDiagnosticChannel> f = factory ?? (_ =>
        {
            IDiagnosticChannel ch = new SimulatorChannel(Recording);
            if (live) ch = new LiveSimulatorChannel(ch, LiveCatalog, clock);
            if (wrap is not null) ch = wrap(ch);
            if (gated) ch = Gate = new GateChannel(ch);
            return ch;
        });
        Action<Action> dispatch = a => a();
        Connection = new ConnectionViewModel(Database, Log, f, () => new[] { "COM3", "COM4" });
        LogVm = new LogViewModel(Log, Saver, dispatch);

        Settings = new UserSettingsStore(SettingsFolder);
        Faults = new FaultsViewModel(Connection, Catalog, Saver, s => { Confirms.Add(s); return Task.FromResult(ConfirmAnswer); }, dispatch, rules, Settings, LiveCatalog);
        LiveData = new LiveDataViewModel(Connection, LiveCatalog, Settings,
            LivePresets.Load(Path.Combine(B78Folder, "live-presets.json")), EcuSupplierMap.Load(B78Folder),
            RecordingsFolder, Saver, () => Task.FromResult(PickedRecording),
            async s =>
            {
                NameSuggestions.Add(s);
                NameAskedInDispatch.Add(_inDispatch);
                if (NameBoxGate is { } gate) await gate;
                return NameAnswer(s);
            },
            a => { Interlocked.Increment(ref _liveDispatches); var was = _inDispatch; _inDispatch = true; try { a(); } finally { _inDispatch = was; } },
            clock, openRecordingFile);
    }

    private void AddExchange(ushort req, ushort resp, byte[] q, byte[] a)
    {
        Recording.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Request, req, q, null));
        Recording.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Response, resp, a, null));
    }

    private void AddModule(ushort req, ushort resp, params byte[] fault)
    {
        AddExchange(req, resp, new byte[] { 0x10, 0x03 }, new byte[] { 0x50, 0x03 });
        AddExchange(req, resp, new byte[] { 0x19, 0x02, 0x09 }, new byte[] { 0x59, 0x02, 0xFF }.Concat(fault).ToArray());
    }

    private VehicleDatabase BuildTestDatabase()
    {
        var dir = Path.Combine(_temp, "vehicles", "test-car");
        Directory.CreateDirectory(Path.Combine(dir, "modules"));
        File.WriteAllText(Path.Combine(dir, "vehicle.json"), "{\"id\":\"test-car\",\"name\":\"Test car\",\"vinPatterns\":[\"^VF7\"]}");
        File.WriteAllText(Path.Combine(dir, "modules", "01-bsi.json"),
            "{\"id\":\"bsi\",\"name\":\"BSI\",\"protocol\":\"uds\",\"requestId\":\"752\",\"responseId\":\"652\",\"busSpeedKbps\":500,\"verified\":true,\"source\":\"test\",\"dtcs\":{}}");
        File.WriteAllText(Path.Combine(dir, "modules", "02-abs.json"),
            "{\"id\":\"abs\",\"name\":\"ABS\",\"protocol\":\"uds\",\"requestId\":\"6AD\",\"responseId\":\"68D\",\"busSpeedKbps\":500,\"verified\":false,\"source\":\"test\",\"dtcs\":{}}");
        return VehicleDatabase.LoadFrom(_temp);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
    }
}
