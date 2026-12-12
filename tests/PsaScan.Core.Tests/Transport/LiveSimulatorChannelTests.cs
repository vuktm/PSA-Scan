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
        // Everything set is a real PID or a "next range" marker (0x20/0x40/0x60).
        all.Where(p => p % 0x20 != 0).Should().BeEquivalentTo(expected);
        all.Should().Contain(new[] { 0x20, 0x40 }).And.NotContain(0x60);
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
            bars.Add(v.Number!.Value / 100.0);           // kPa -> bar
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
}
