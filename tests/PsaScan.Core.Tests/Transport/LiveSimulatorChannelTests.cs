using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Protocols;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;

namespace PsaScan.Core.Tests.Transport;

public class LiveSimulatorChannelTests
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");
    private static string Vehicle => Path.Combine(Data, "vehicles", "citroen-c4-picasso-b78");
    private static readonly TimeSpan T = TimeSpan.FromSeconds(1);
    private static readonly ReadingCatalog Cat = ReadingCatalog.Load(Data, Vehicle);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(LiveSimulatorChannel Ch, Clock Clock)> Open()
    {
        var clock = new Clock();
        var ch = new LiveSimulatorChannel(new SimulatorChannel(new TrafficLog()), Cat, clock);
        await ch.OpenAsync(CancellationToken.None);
        return (ch, clock);
    }

    private static Task<byte[]> Obd(LiveSimulatorChannel ch, byte pid) =>
        ch.SendAsync(0x7E0, 0x7E8, new byte[] { 0x01, pid }, T, CancellationToken.None);

    private static HashSet<int> Decode(byte[] r, int baseId)
    {
        var set = new HashSet<int>();
        for (var k = 1; k <= 32; k++)
            if ((r[2 + (k - 1) / 8] & (0x80 >> ((k - 1) % 8))) != 0) set.Add(baseId + k);
        return set;
    }

    [Fact]
    public async Task Pid_support_bitmap_includes_23()
    {
        var (ch, _) = await Open();
        var all = new HashSet<int>();
        foreach (var b in new byte[] { 0x00, 0x20, 0x40, 0x60 })
        {
            var r = await Obd(ch, b);
            r.Take(2).Should().Equal(0x41, b);
            r.Length.Should().Be(6);
            all.UnionWith(Decode(r, b));
        }
        var expected = Cat.Standard.Select(s => (int)s.Identifier).ToHashSet();
        expected.Should().Contain(0x23);
        expected.Add(0x01); // engine light status, for auto-record on fault (not a table reading)
        // Everything set is a real PID or a "next range" marker (0x20/0x40/0x60).
        all.Where(p => p % 0x20 != 0).Should().BeEquivalentTo(expected);
        all.Should().Contain(new[] { 0x20, 0x40 }).And.NotContain(0x60);
    }

    [Fact]
    public async Task Answers_01_01_with_engine_light_off_and_no_codes_by_default_and_follows_the_script()
    {
        var (ch, _) = await Open();
        (await Obd(ch, 0x01)).Should().Equal(0x41, 0x01, 0x00, 0x00, 0x00, 0x00);

        ch.StoredEngineCodes = 2;
        (await Obd(ch, 0x01)).Should().Equal(0x41, 0x01, 0x02, 0x00, 0x00, 0x00);
        ch.EngineLight = true;
        (await Obd(ch, 0x01)).Should().Equal(0x41, 0x01, 0x82, 0x00, 0x00, 0x00);
        ch.StoredEngineCodes = 500; // clamped to the 7 bits there are
        (await Obd(ch, 0x01))[2].Should().Be(0xFF);
    }

    [Fact]
    public async Task Unsupported_pid_throws_no_response()
    {
        var (ch, _) = await Open();
        var act = () => Obd(ch, 0x07);
        await act.Should().ThrowAsync<NoResponseException>();
    }

    [Fact]
    public async Task Rail_pressure_varies_over_time()
    {
        var (ch, clock) = await Open();
        var def = Cat.Standard.Single(r => r.Id == "obd.0123");
        var bars = new List<double>();
        for (var s = 0; s <= 20; s++)
        {
            clock.Now = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero).AddSeconds(s);
            var r = await Obd(ch, 0x23);
            var v = ReadingDecoder.Decode(def, r.AsSpan(2));
            v.Status.Should().Be(ValueStatus.Ok);
            v.Units.Should().Be("bar");
            bars.Add(v.Number!.Value);
        }
        bars.Min().Should().BeInRange(249, 260);
        bars.Max().Should().BeInRange(1190, 1201);
        bars.Distinct().Count().Should().BeGreaterThan(5);
    }

    [Fact]
    public async Task Rpm_and_coolant_move_within_range()
    {
        var (ch, clock) = await Open();
        var rpm = Cat.Standard.Single(r => r.Id == "obd.010C");
        var cool = Cat.Standard.Single(r => r.Id == "obd.0105");
        var start = clock.Now;
        var rpms = new List<double>();
        for (var s = 0; s <= 20; s++)
        {
            clock.Now = start.AddSeconds(s);
            rpms.Add(ReadingDecoder.Decode(rpm, (await Obd(ch, 0x0C)).AsSpan(2)).Number!.Value);
        }
        rpms.Min().Should().BeInRange(779, 800);
        rpms.Max().Should().BeInRange(2900, 3001);
        clock.Now = start.AddMinutes(30);
        ReadingDecoder.Decode(cool, (await Obd(ch, 0x05)).AsSpan(2)).Number!.Value.Should().BeInRange(85, 90);
    }

    [Fact]
    public async Task Soot_rises_slowly()
    {
        var (ch, clock) = await Open();
        var def = Cat.For("engine", "EDC17C10_BR2").Single(r => r.Id.EndsWith("lidCB.TOTAL_WEIGHT_SOOT_PARTICLE_FILTER"));
        async Task<double> Soot()
        {
            var r = await ch.SendAsync(0x752, 0x652, new byte[] { 0x21, 0xCB }, T, CancellationToken.None);
            return ReadingDecoder.Decode(def, r.AsSpan(2)).Number!.Value;
        }
        var a = await Soot();
        clock.Now = clock.Now.AddMinutes(10);
        var b = await Soot();
        b.Should().BeGreaterThan(a);
    }

    [Fact]
    public async Task Lid_answers_have_record_length()
    {
        var (ch, clock) = await Open();
        clock.Now = clock.Now.AddSeconds(7);
        var defs = Cat.For("engine", "EDC17C10_BR2").Where(r => r.EcuModel == "EDC17C10_BR2").ToList();
        defs.Should().NotBeEmpty();
        foreach (var d in defs)
        {
            var r = await ch.SendAsync(0x752, 0x652, new byte[] { 0x21, (byte)d.Identifier }, T, CancellationToken.None);
            r.Take(2).Should().Equal(0x61, (byte)d.Identifier);
            r.Length.Should().Be(2 + d.RecordLength, d.Id);
            ReadingDecoder.Decode(d, r.AsSpan(2)).Status.Should().Be(ValueStatus.Ok, d.Id);
        }
    }

    [Fact]
    public async Task Bsi_did_answers_decode_ok()
    {
        var (ch, _) = await Open();
        var defs = Cat.For("bsi", "BSI2010");
        defs.Should().NotBeEmpty();
        foreach (var d in defs)
        {
            var r = await ch.SendAsync(0x752, 0x652, new byte[] { 0x22, (byte)(d.Identifier >> 8), (byte)d.Identifier }, T, CancellationToken.None);
            r.Take(3).Should().Equal(0x62, (byte)(d.Identifier >> 8), (byte)d.Identifier);
            ReadingDecoder.Decode(d, r.AsSpan(3)).Status.Should().Be(ValueStatus.Ok, d.Id);
        }
    }

    [Fact]
    public async Task Obd_readings_all_decode_ok()
    {
        var (ch, _) = await Open();
        foreach (var d in Cat.Standard)
        {
            var r = await Obd(ch, (byte)d.Identifier);
            ReadingDecoder.Decode(d, r.AsSpan(2)).Status.Should().Be(ValueStatus.Ok, d.Id);
        }
    }

    [Fact]
    public async Task Sessions_and_tester_present_are_answered()
    {
        var (ch, _) = await Open();
        (await ch.SendAsync(0x752, 0x652, new byte[] { 0x10, 0xC0 }, T, default)).Should().Equal(0x50, 0xC0);
        (await ch.SendAsync(0x752, 0x652, new byte[] { 0x10, 0x03 }, T, default)).Take(2).Should().Equal(0x50, 0x03);
        (await ch.SendAsync(0x752, 0x652, new byte[] { 0x3E }, T, default)).Should().Equal(0x7E);
        (await ch.SendAsync(0x752, 0x652, new byte[] { 0x3E, 0x00 }, T, default)).Should().Equal(0x7E, 0x00);
    }

    [Fact]
    public async Task Detector_finds_EDC17C10_BR2()
    {
        var (ch, _) = await Open();
        var engine = new ModuleDefinition("engine", "Engine", ProtocolKind.Auto, 0x752, 0x652, 500, false, "test", new Dictionary<string, string>());
        var model = await EngineModelDetector.DetectAsync(ch, engine, Cat, EcuSupplierMap.Load(Vehicle)["engine"], T, CancellationToken.None);
        model.Should().Be("EDC17C10_BR2");
    }

    [Fact]
    public async Task Falls_back_to_inner_for_fault_requests()
    {
        var log = new TrafficLog();
        log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Request, 0x752, new byte[] { 0x19, 0x02, 0x09 }, null));
        log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Response, 0x652, new byte[] { 0x59, 0x02, 0xFF }, null));
        var ch = new LiveSimulatorChannel(new SimulatorChannel(log), Cat);
        await ch.OpenAsync(CancellationToken.None);

        (await ch.SendAsync(0x752, 0x652, new byte[] { 0x19, 0x02, 0x09 }, T, default)).Should().Equal(0x59, 0x02, 0xFF);
        var act = () => ch.SendAsync(0x752, 0x652, new byte[] { 0x19, 0x02, 0x08 }, T, default);
        await act.Should().ThrowAsync<NoResponseException>();
    }

    /// <summary>Every preset reading: (plausible min, max, moves visibly within 10 s).</summary>
    public static TheoryData<string, double, double, bool> PresetReadings => new()
    {
        { "obd.010C", 780, 3000, true },          // rpm
        { "obd.0105", -40, 95, false },           // coolant °C (warms up slowly)
        { "obd.010B", 95, 230, true },            // boost / MAP kPa
        { "obd.0110", 5, 50, true },              // air flow g/s
        { "obd.0104", 15, 75, true },             // load %
        { "obd.0142", 13.5, 14.6, true },         // battery V
        { "obd.0123", 250, 1200, true },          // rail bar
        { E + "lidCB.TOTAL_WEIGHT_SOOT_PARTICLE_FILTER", 5, 30, false },
        { E + "lidCB.DIFFERENCE_PRESSURE_BETWEEN_PARTICULATE_EMISSION", 5, 40, true },
        { E + "lidCB.DISTANCE_TRAVELLED_SINCE_LAST_REGENERATION", 0, 400, false },
        { E + "lidCB.STATUS_REGENERATION", 0, 1, false },
        { E + "lidCA.LOW_ADDITIVE_LEVEL_REACHED", 0, 1, false },
        { E + "lidD1.QUANTITY_ADDITIVE", 100, 150, false },
        { E + "lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_1", -0.6, 0.6, true },
        { E + "lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_2", 1.0, 2.0, true },
        { E + "lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_3", -0.6, 0.6, true },
        { E + "lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_4", -0.6, 0.6, true },
    };

    private const string E = "engine.EDC17C10_BR2.";

    private static async Task<DecodedValue> Read(LiveSimulatorChannel ch, ReadingDefinition d)
    {
        var (req, skip) = d.Service switch
        {
            ReadingService.Obd01 => (new byte[] { 0x01, (byte)d.Identifier }, 2),
            ReadingService.Kwp21 => (new byte[] { 0x21, (byte)d.Identifier }, 2),
            _ => (new byte[] { 0x22, (byte)(d.Identifier >> 8), (byte)d.Identifier }, 3),
        };
        var r = await ch.SendAsync(d.Service == ReadingService.Obd01 ? (ushort)0x7E0 : (ushort)0x752, 0x652, req, T, CancellationToken.None);
        return ReadingDecoder.Decode(d, r.AsSpan(skip));
    }

    [Theory]
    [MemberData(nameof(PresetReadings))]
    public async Task Preset_readings_are_plausible_and_the_moving_ones_move(string id, double min, double max, bool moves)
    {
        var (ch, clock) = await Open();
        var def = Cat.Find(id)!;
        def.Should().NotBeNull();
        var start = clock.Now;
        var seen = new List<double>();
        for (var ms = 0; ms <= 10_000; ms += 500)
        {
            clock.Now = start.AddMilliseconds(ms);
            var v = await Read(ch, def);
            v.Status.Should().Be(ValueStatus.Ok, id);
            v.Number!.Value.Should().BeInRange(min, max, $"{id} at {ms} ms");
            seen.Add(v.Number.Value);
        }
        // and still plausible half an hour in
        clock.Now = start.AddMinutes(30);
        (await Read(ch, def)).Number!.Value.Should().BeInRange(min, max, id + " after 30 min");
        if (moves) seen.Distinct().Count().Should().BeGreaterThan(2, id + " should move within 10 s");
    }

    [Fact]
    public async Task Regeneration_is_mostly_inactive_with_an_occasional_active_period()
    {
        var (ch, clock) = await Open();
        var def = Cat.Find(E + "lidCB.STATUS_REGENERATION")!;
        var start = clock.Now;
        var active = 0;
        for (var s = 0; s < 600; s += 5)
        {
            clock.Now = start.AddSeconds(s);
            if ((await Read(ch, def)).Number == 1) active++;
        }
        active.Should().BeGreaterThan(0).And.BeLessThan(40);
    }

    [Fact]
    public async Task Live_requests_wait_the_configured_latency_and_can_be_cancelled()
    {
        var ch = new LiveSimulatorChannel(new SimulatorChannel(new TrafficLog()), Cat, latency: TimeSpan.FromMilliseconds(40));
        await ch.OpenAsync(CancellationToken.None);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) await Obd(ch, 0x0C);
        sw.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(190));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5));
        var slow = new LiveSimulatorChannel(new SimulatorChannel(new TrafficLog()), Cat, latency: TimeSpan.FromSeconds(30));
        await slow.OpenAsync(CancellationToken.None);
        var act = () => slow.SendAsync(0x7E0, 0x7E8, new byte[] { 0x01, 0x0C }, T, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
