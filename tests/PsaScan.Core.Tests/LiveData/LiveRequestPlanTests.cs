using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;
using PsaScan.Core.Protocols;

namespace PsaScan.Core.Tests.LiveData;

public class LiveRequestPlanTests
{
    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");

    private static ModuleDefinition Mod(string id, ushort req, ushort resp) =>
        new(id, id, ProtocolKind.Auto, req, resp, 500, false, "test", new Dictionary<string, string>());

    private static readonly VehicleProfile Vehicle = new("v", "V", new List<string>(),
        new List<ModuleDefinition> { Mod("engine", 0x752, 0x652), Mod("bsi", 0x765, 0x665) });

    private static ReadingDefinition R(string id, string module, ReadingService s, ushort ident) =>
        new(id, module, null, id, "G", s, ident, 1, new List<ReadingParam>(), "test", false, null);

    [Fact]
    public void Params_of_one_record_share_one_request()
    {
        var plan = LiveRequestPlan.Build(Vehicle, new[]
        {
            R("a", "bsi", ReadingService.Uds22, 0x1234),
            R("b", "bsi", ReadingService.Uds22, 0x1234),
            R("c", "bsi", ReadingService.Uds22, 0x1235),
        });
        plan.Should().HaveCount(2);
        plan[0].Readings.Select(r => r.Id).Should().Equal("a", "b");
        plan[0].Payload.Should().Equal(0x22, 0x12, 0x34);
        plan[0].RequestId.Should().Be(0x765);
        plan[0].ResponseId.Should().Be(0x665);
    }

    [Fact]
    public void Obd_uses_7E0()
    {
        var plan = LiveRequestPlan.Build(Vehicle, new[] { R("rpm", "engine", ReadingService.Obd01, 0x0C) });
        var req = plan.Should().ContainSingle().Subject;
        req.RequestId.Should().Be(0x7E0);
        req.ResponseId.Should().Be(0x7E8);
        req.Payload.Should().Equal(0x01, 0x0C);
    }

    [Fact]
    public void Ordered_by_module_then_service()
    {
        var plan = LiveRequestPlan.Build(Vehicle, new[]
        {
            R("u-bsi", "bsi", ReadingService.Uds22, 0x0001),
            R("k-bsi", "bsi", ReadingService.Kwp21, 0x02),
            R("u-eng", "engine", ReadingService.Uds22, 0x0003),
            R("k-eng", "engine", ReadingService.Kwp21, 0x04),
            R("o", "engine", ReadingService.Obd01, 0x05),
        });
        plan.Select(p => p.Readings[0].Id).Should().Equal("o", "k-eng", "u-eng", "k-bsi", "u-bsi");
        plan[1].Payload.Should().Equal(0x21, 0x04);
    }

    [Fact]
    public void Unknown_module_throws_naming_the_reading()
    {
        var act = () => LiveRequestPlan.Build(Vehicle, new[] { R("ghost", "nope", ReadingService.Uds22, 1) });
        act.Should().Throw<ArgumentException>().WithMessage("*ghost*");
    }

    [Fact]
    public void Every_built_payload_is_allowed()
    {
        var vehicle = VehicleDatabase.LoadFrom(RealData).Profiles.Single(p => p.Id == "citroen-c4-picasso-b78");
        var catalog = ReadingCatalog.Load(RealData, Path.Combine(RealData, "vehicles", vehicle.Id));
        var all = catalog.Standard.ToList();
        foreach (var m in vehicle.Modules)
            foreach (var model in catalog.ModelsFor(m.Id))
                all.AddRange(catalog.For(m.Id, model));
        all.Should().NotBeEmpty();

        var plan = LiveRequestPlan.Build(vehicle, all);
        plan.Should().NotBeEmpty();
        plan.Should().OnlyContain(r => LiveRequestPlan.IsAllowed(r.Payload));
    }

    [Theory]
    [InlineData("10 03")] [InlineData("10 C0")] [InlineData("3E 00")] [InlineData("3E")]
    [InlineData("22 F1 90")] [InlineData("21 A0")] [InlineData("01 0C")] [InlineData("21 87 12 34")]
    public void Accepts_permitted_forms(string hex) =>
        LiveRequestPlan.IsAllowed(Convert.FromHexString(hex.Replace(" ", ""))).Should().BeTrue();

    [Theory]
    [InlineData("")] [InlineData("2E F1 90 00")] [InlineData("31 01 FF 00")] [InlineData("14 FF FF FF")]
    [InlineData("30 00 00")] [InlineData("27 01")] [InlineData("22 F1 90 00")] [InlineData("22 F1")]
    [InlineData("21")] [InlineData("21 01 02")] [InlineData("01")] [InlineData("01 0C 0D")]
    [InlineData("10 01")] [InlineData("10 03 00")] [InlineData("3E 01")] [InlineData("3E 00 00")]
    [InlineData("21 87 12")] [InlineData("21 88 12 34")] [InlineData("21 A0 12 34")] [InlineData("21 87 12 34 56")]
    public void Rejects_writes_and_routines(string hex) =>
        LiveRequestPlan.IsAllowed(Convert.FromHexString(hex.Replace(" ", ""))).Should().BeFalse();
}
