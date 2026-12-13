using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Protocols;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;

namespace PsaScan.Core.Tests.LiveData;

public class FaultSnapshotTests
{
    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");
    private static string RealVehicle => Path.Combine(RealData, "vehicles", "citroen-c4-picasso-b78");
    private static readonly ReadingCatalog Cat = ReadingCatalog.Load(RealData, RealVehicle);
    private static readonly TimeSpan T = TimeSpan.FromSeconds(1);

    private static readonly ModuleDefinition Engine =
        new("engine", "Engine", ProtocolKind.Auto, 0x6A8, 0x688, 500, false, "test", new Dictionary<string, string>());

    private static SnapshotRecord Edc => Cat.Snapshots("engine", "EDC17C10_BR2").Single();

    /// <summary>44-byte EDC17 record: code, coolant 90 °C, 2000 rpm, rail 800 bar, battery 14.1 V, 123456 km.</summary>
    private static byte[] Record(ushort code, int length = 44)
    {
        var d = new byte[length];
        d[0] = (byte)(code >> 8); d[1] = (byte)code;
        d[5] = 130;                               // 6.7-6.0 coolant, offset -40
        d[6] = 0x1F; d[7] = 0x40;                 // 7.7-8.0 rpm ×0.25 → 8000 → 2000
        d[8] = 0x1F; d[9] = 0x40;                 // 9.7-10.0 rail ×0.1 → 800
        d[16] = 0x37; d[17] = 0x14;               // 17.7-18.0 battery ×0.001 → 14100 → 14.1
        d[22] = 0x01; d[23] = 0xE2; d[24] = 0x40; // 23.7-25.0 mileage 123456
        return d;
    }

    private static byte[] Positive(byte[] data) => new byte[] { 0x61, 0x87 }.Concat(data).ToArray();

    private sealed class Chan : IDiagnosticChannel
    {
        public readonly List<byte[]> Sent = new();
        public required Func<byte[], byte[]> Respond;
        public string Description => "fake";
        public bool IsOpen => true;
        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<byte[]> SendAsync(ushort req, ushort resp, byte[] request, TimeSpan timeout, CancellationToken ct)
        {
            Sent.Add(request);
            ct.ThrowIfCancellationRequested();
            try { return Task.FromResult(Respond(request)); }
            catch (Exception ex) { return Task.FromException<byte[]>(ex); }
        }
        public IEnumerable<string> SentHex => Sent.Select(p => string.Join(" ", p.Select(b => b.ToString("X2"))));
    }

    private static Func<byte[], byte[]> Session(Func<byte[], byte[]> then) =>
        r => r[0] == 0x10 ? new byte[] { 0x50, r[1] } : then(r);

    // ---- catalog ------------------------------------------------------------------------------------------

    [Fact]
    public void Catalog_loads_EDC17_snapshot_with_fault_independent_params()
    {
        var s = Edc;
        (s.ModuleId, s.EcuModel, s.Lid, s.RecordLength).Should().Be(("engine", "EDC17C10_BR2", (byte)0x87, 44));
        s.Selector.Name.Should().Be("DTC_CODE");
        s.Params.Select(p => p.Name).Should().Equal(
            "DTC_CODE", "ENGINE_COOLANT_TEMPERATURE", "ENGINE_SPEED", "PRESSURE_RAIL", "TURBOCHARGING_PRESSURE",
            "VEHICLE_SPEED", "INLET_AIR_TEMPERATURE", "ATMOSPHERIC_PRESSURE", "BATTERY_VOLTAGE",
            "VEHICLE_MILEAGE_WHEN_FAULT_APPEARED");
        Cat.Snapshots("engine", "HDI_SID807_BR2").Should().ContainSingle();
        Cat.Snapshots("engine", "NOPE").Should().BeEmpty();
        Cat.Snapshots("bsi", "BSI2010").Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_params_are_not_live_readings()
    {
        Cat.For("engine", "EDC17C10_BR2").Should().NotContain(r => r.Service == ReadingService.Kwp21 && r.Identifier == 0x87);
    }

    // ---- decoder ------------------------------------------------------------------------------------------

    [Fact]
    public void Decoder_decodes_snapshot_values()
    {
        var values = ReadingDecoder.DecodeSnapshot(Edc, Record(0x2463));
        values.Should().HaveCount(Edc.Params.Count - 1);
        values.Should().OnlyContain(v => v.Status == ValueStatus.Ok);
        values[0].Number.Should().Be(90);
        values[1].Number.Should().Be(2000);
        values[2].Number.Should().BeApproximately(800, 1e-9);
        values[7].Number.Should().BeApproximately(14.1, 1e-9);
        values[8].Number.Should().Be(123456);
        values[0].ReadingId.Should().Be("engine.EDC17C10_BR2.lid87.ENGINE_COOLANT_TEMPERATURE");
        ReadingDecoder.SnapshotCode(Edc, Record(0x2463)).Should().Be(0x2463);
    }

    [Fact]
    public void Decoder_wrong_length_gives_wrong_model_values()
    {
        ReadingDecoder.DecodeSnapshot(Edc, Record(0x2463, 40)).Should().OnlyContain(v => v.Status == ValueStatus.WrongModel);
    }

    // ---- allowed requests ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("21 87 12 34", true)] [InlineData("21 87", true)]
    [InlineData("21 87 12", false)] [InlineData("21 88 12 34", false)] [InlineData("21 87 12 34 56", false)]
    [InlineData("22 87 12 34", false)]
    public void IsAllowed_snapshot_forms(string hex, bool allowed) =>
        LiveRequestPlan.IsAllowed(Convert.FromHexString(hex.Replace(" ", ""))).Should().Be(allowed);

    // ---- reader -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Option_form_answered_gives_values()
    {
        var ch = new Chan { Respond = Session(r => Positive(Record(0x2463))) };
        var s = await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default);
        s.Should().NotBeNull();
        s!.Dtc.Should().Be(0x2463);
        s.Values.Should().HaveCount(9);
        s.Values[1].Number.Should().Be(2000);
        ch.SentHex.Should().Equal("10 C0", "21 87 24 63");
    }

    [Fact]
    public async Task Option_refused_then_plain_form_with_matching_code_gives_values()
    {
        var ch = new Chan
        {
            Respond = Session(r => r.Length == 4 ? new byte[] { 0x7F, 0x21, 0x12 } : Positive(Record(0x2463))),
        };
        var s = await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default);
        s.Should().NotBeNull();
        s!.Values[0].Number.Should().Be(90);
        ch.SentHex.Should().Equal("10 C0", "21 87 24 63", "21 87");
    }

    [Fact]
    public async Task Option_unanswered_then_plain_form_is_tried()
    {
        var ch = new Chan
        {
            Respond = Session(r => r.Length == 4 ? throw new NoResponseException("none") : Positive(Record(0x2463))),
        };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task Plain_form_with_other_code_gives_null()
    {
        var ch = new Chan
        {
            Respond = Session(r => r.Length == 4 ? new byte[] { 0x7F, 0x21, 0x12 } : Positive(Record(0x0101))),
        };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task Option_form_with_other_code_gives_null()
    {
        var ch = new Chan { Respond = Session(r => Positive(Record(0x0101))) };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task No_answer_gives_null()
    {
        var ch = new Chan { Respond = _ => throw new NoResponseException("none") };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task Both_forms_refused_gives_null()
    {
        var ch = new Chan { Respond = Session(r => new byte[] { 0x7F, 0x21, 0x31 }) };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().BeNull();
    }

    [Fact]
    public async Task Refused_session_gives_null_and_sends_nothing_else()
    {
        var ch = new Chan { Respond = r => new byte[] { 0x7F, r[0], 0x12 } };
        (await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default)).Should().BeNull();
        ch.SentHex.Should().Equal("10 C0");
    }

    [Fact]
    public async Task Only_allowed_payloads_are_sent()
    {
        var ch = new Chan { Respond = Session(r => new byte[] { 0x7F, 0x21, 0x12 }) };
        await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default);
        ch.Sent.Should().NotBeEmpty().And.OnlyContain(p => LiveRequestPlan.IsAllowed(p));
    }

    [Fact]
    public async Task Disconnect_propagates()
    {
        var ch = new Chan { Respond = _ => throw new AdapterDisconnectedException("gone") };
        var act = () => FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default);
        await act.Should().ThrowAsync<AdapterDisconnectedException>();
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ch = new Chan { Respond = Session(r => Positive(Record(0x2463))) };
        var act = () => FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- demo ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Simulator_answers_option_form_with_the_code_echoed()
    {
        var ch = new LiveSimulatorChannel(new SimulatorChannel(new TrafficLog()), Cat);
        await ch.OpenAsync(default);
        var s = await FaultSnapshotReader.ReadAsync(ch, Engine, Edc, 0x2463, T, default);
        s.Should().NotBeNull();
        s!.Values.Should().OnlyContain(v => v.Status == ValueStatus.Ok);
        var byName = Edc.Params.Skip(1).Zip(s.Values).ToDictionary(x => x.First.Name, x => x.Second.Number!.Value);
        byName["ENGINE_SPEED"].Should().BeInRange(700, 4500);
        byName["ENGINE_COOLANT_TEMPERATURE"].Should().BeInRange(-20, 110);
        byName["PRESSURE_RAIL"].Should().BeInRange(200, 1800);
        byName["BATTERY_VOLTAGE"].Should().BeInRange(11, 15);
        byName["ATMOSPHERIC_PRESSURE"].Should().BeInRange(900, 1100);
        byName["VEHICLE_MILEAGE_WHEN_FAULT_APPEARED"].Should().BeInRange(10_000, 300_000);
    }

    [Fact]
    public async Task Simulator_answers_plain_form_with_the_latest_demo_fault()
    {
        var log = new TrafficLog();
        log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Request, 0x6A8, new byte[] { 0x19, 0x02, 0x09 }, null));
        log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Response, 0x688,
            new byte[] { 0x59, 0x02, 0xFF, 0x01, 0x23, 0x00, 0x09, 0x24, 0x63, 0x00, 0x09 }, null));
        var ch = new LiveSimulatorChannel(new SimulatorChannel(log), Cat);
        await ch.OpenAsync(default);

        var r = await ch.SendAsync(0x6A8, 0x688, new byte[] { 0x21, 0x87 }, T, default);
        r.Take(4).Should().Equal(0x61, 0x87, 0x24, 0x63);
        r.Length.Should().Be(2 + 44);
    }

    [Fact]
    public async Task Simulator_without_demo_faults_does_not_answer_plain_form()
    {
        var ch = new LiveSimulatorChannel(new SimulatorChannel(new TrafficLog()), Cat);
        await ch.OpenAsync(default);
        var act = () => ch.SendAsync(0x6A8, 0x688, new byte[] { 0x21, 0x87 }, T, default);
        await act.Should().ThrowAsync<NoResponseException>();
    }
}
