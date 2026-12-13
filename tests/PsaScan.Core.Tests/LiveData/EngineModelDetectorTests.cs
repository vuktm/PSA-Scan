using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Protocols;
using PsaScan.Core.Transport;

namespace PsaScan.Core.Tests.LiveData;

public class EngineModelDetectorTests
{
    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");
    private static string RealVehicle => Path.Combine(RealData, "vehicles", "citroen-c4-picasso-b78");
    private static readonly TimeSpan T = TimeSpan.FromSeconds(1);

    private static readonly ModuleDefinition Engine =
        new("engine", "Engine", ProtocolKind.Auto, 0x752, 0x652, 500, false, "test", new Dictionary<string, string>());

    private static ReadingCatalog Cat => ReadingCatalog.Load(RealData, RealVehicle);
    private static IReadOnlyDictionary<string, string> Suppliers => EcuSupplierMap.Load(RealVehicle)["engine"];

    private sealed class Chan : IDiagnosticChannel
    {
        public readonly List<byte[]> Sent = new();
        public Func<byte[], byte[]> Respond = DefaultRespond(3);
        public string Description => "fake";
        public bool IsOpen => true;
        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<byte[]> SendAsync(ushort req, ushort resp, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            Sent.Add(request);
            try { return Task.FromResult(Respond(request)); }
            catch (Exception ex) { return Task.FromException<byte[]>(ex); }
        }

        /// <summary>Raw 16-bit NAME_SUPPLIER value (bytes 6-7 of the 17-byte record).</summary>
        public static Func<byte[], byte[]> DefaultRespond(int supplier) => r =>
        {
            if (r[0] == 0x10) return new byte[] { 0x50, r[1] };
            var data = new byte[17];
            data[5] = (byte)(supplier >> 8); data[6] = (byte)supplier;
            return new byte[] { 0x61, 0x80 }.Concat(data).ToArray();
        };
    }

    [Fact]
    public async Task Single_candidate_returns_without_sending()
    {
        var dir = Path.Combine(Path.GetTempPath(), "psascan-" + Guid.NewGuid().ToString("N"));
        var d = Path.Combine(dir, "readings", "engine");
        Directory.CreateDirectory(d);
        try
        {
            File.WriteAllText(Path.Combine(d, "ONLY.json"),
                """{ "moduleId":"engine","ecuModel":"ONLY","source":"t","readings":[],"identification":[] }""");
            var cat = ReadingCatalog.Load(RealData, dir);
            var ch = new Chan();
            (await EngineModelDetector.DetectAsync(ch, Engine, cat, new Dictionary<string, string>(), T, default)).Should().Be("ONLY");
            ch.Sent.Should().BeEmpty();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Bosch_supplier_detects_EDC17C10_BR2()
    {
        var ch = new Chan { Respond = Chan.DefaultRespond(3) };
        (await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default)).Should().Be("EDC17C10_BR2");
    }

    [Fact]
    public async Task Continental_supplier_detects_HDI_SID807_BR2()
    {
        var ch = new Chan { Respond = Chan.DefaultRespond(4) };
        (await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default)).Should().Be("HDI_SID807_BR2");
    }

    [Fact]
    public async Task Unknown_supplier_gives_null()
    {
        var ch = new Chan { Respond = Chan.DefaultRespond(5) }; // SAGEM
        (await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task No_answer_gives_null()
    {
        var ch = new Chan { Respond = _ => throw new NoResponseException("none") };
        (await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task Negative_session_gives_null()
    {
        var ch = new Chan { Respond = r => new byte[] { 0x7F, r[0], 0x22 } };
        (await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default)).Should().BeNull();
        ch.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task Only_allowed_payloads_sent()
    {
        var ch = new Chan();
        await EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default);
        ch.Sent.Select(p => string.Join(" ", p.Select(b => b.ToString("X2")))).Should().Equal("10 C0", "21 80");
        ch.Sent.Should().OnlyContain(p => LiveRequestPlan.IsAllowed(p));
    }

    [Fact]
    public async Task Disconnect_propagates()
    {
        var ch = new Chan { Respond = _ => throw new AdapterDisconnectedException("gone") };
        var act = () => EngineModelDetector.DetectAsync(ch, Engine, Cat, Suppliers, T, default);
        await act.Should().ThrowAsync<AdapterDisconnectedException>();
    }
}
