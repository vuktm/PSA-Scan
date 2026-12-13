using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.Protocols;

namespace PsaScan.Core.Tests.Database;

public class VehicleDatabaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psascan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");

    private void WriteVehicle(params string[] moduleJson)
    {
        var dir = Path.Combine(_root, "vehicles", "test-car");
        Directory.CreateDirectory(Path.Combine(dir, "modules"));
        File.WriteAllText(Path.Combine(dir, "vehicle.json"),
            "{\"id\":\"test\",\"name\":\"Test\",\"vinPatterns\":[\"^VF7\"]}");
        for (var i = 0; i < moduleJson.Length; i++)
            File.WriteAllText(Path.Combine(dir, "modules", $"{i:00}-m.json"), moduleJson[i]);
    }

    private static string Module(string id, string req, string source = "\"s\"") =>
        $"{{\"id\":\"{id}\",\"name\":\"N\",\"protocol\":\"auto\",\"requestId\":\"{req}\",\"responseId\":\"652\",\"verified\":false,\"source\":{source}}}";

    [Fact]
    public void Load_RealDataFolder_HasB78WithNineModules()
    {
        var db = VehicleDatabase.LoadFrom(RealData);
        var b78 = db.Profiles.Should().ContainSingle(p => p.Id == "citroen-c4-picasso-b78").Subject;
        b78.Modules.Should().HaveCount(9);
        b78.Modules.Select(m => m.Id).Should().Equal(
            "engine", "bsi", "abs-esp", "airbag", "gearbox", "cluster", "steering-column", "power-steering", "climate");
        b78.Modules.Should().OnlyContain(m => !m.Verified && m.Source.Length > 0 && m.Protocol == ProtocolKind.Auto && m.BusSpeedKbps == 500);
        var engine = b78.Modules[0];
        engine.RequestId.Should().Be(0x6A8);
        engine.ResponseId.Should().Be(0x688);
    }

    [Fact]
    public void ShortName_comes_from_vehicle_json_and_falls_back_to_name()
    {
        var db = VehicleDatabase.LoadFrom(RealData);
        db.Profiles.Single(p => p.Id == "citroen-c4-picasso-b78").DisplayShortName.Should().Be("C4 Picasso");

        WriteVehicle(Module("a", "752"));
        var test = VehicleDatabase.LoadFrom(_root).Profiles.Single();
        test.ShortName.Should().BeNull();
        test.DisplayShortName.Should().Be("Test");
    }

    [Fact]
    public void Load_DuplicateRequestId_Throws()
    {
        WriteVehicle(Module("a", "752"), Module("b", "752"));
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>().Where(e => e.Message.Contains("752") || e.Reason.Contains("duplicate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Load_DuplicateModuleId_Throws()
    {
        WriteVehicle(Module("a", "752"), Module("a", "753"));
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>();
    }

    [Fact]
    public void Load_BadHex_ThrowsWithFileName()
    {
        WriteVehicle(Module("a", "ZZ"));
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>()
            .Where(e => e.Message.Contains("00-m.json") && e.File.Contains("00-m.json") && e.Reason.Length > 0);
    }

    [Fact]
    public void Load_HexAbove7FF_Throws()
    {
        WriteVehicle(Module("a", "800"));
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>();
    }

    [Fact]
    public void Load_BadJson_ThrowsWithFileName()
    {
        WriteVehicle("{ not json");
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>().Where(e => e.Message.Contains("00-m.json"));
    }

    [Fact]
    public void Load_MissingSource_Throws()
    {
        WriteVehicle("{\"id\":\"a\",\"name\":\"N\",\"protocol\":\"auto\",\"requestId\":\"752\",\"responseId\":\"652\",\"verified\":false}");
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>().Where(e => e.Reason.Contains("source"));
    }

    [Fact]
    public void Load_EmptySource_Throws()
    {
        WriteVehicle(Module("a", "752", "\"\""));
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>();
    }

    [Fact]
    public void Load_UnknownProtocol_Throws()
    {
        WriteVehicle("{\"id\":\"a\",\"name\":\"N\",\"protocol\":\"bogus\",\"requestId\":\"752\",\"responseId\":\"652\",\"verified\":false,\"source\":\"s\"}");
        var act = () => VehicleDatabase.LoadFrom(_root);
        act.Should().Throw<DatabaseException>();
    }

    [Fact]
    public void Load_Defaults_AndCaseInsensitivity()
    {
        WriteVehicle("{\"ID\":\"a\",\"Name\":\"N\",\"Protocol\":\"UDS\",\"RequestId\":\"7e\",\"ResponseId\":\"7F\",\"Verified\":true,\"Source\":\"s\"}");
        var m = VehicleDatabase.LoadFrom(_root).Profiles.Single().Modules.Single();
        m.Protocol.Should().Be(ProtocolKind.Uds);
        m.RequestId.Should().Be(0x7E);
        m.BusSpeedKbps.Should().Be(500);
        m.Dtcs.Should().BeEmpty();
        m.Verified.Should().BeTrue();
    }

    [Fact]
    public void MatchVin_VF7Prefix_ReturnsB78()
    {
        var db = VehicleDatabase.LoadFrom(RealData);
        db.MatchVin("VF7ABCDEFGH123456").Should().Contain(p => p.Id == "citroen-c4-picasso-b78");
        db.MatchVin("vf7abcdefgh123456").Should().Contain(p => p.Id == "citroen-c4-picasso-b78");
        db.MatchVin("WVWZZZ1KZAW000000").Should().BeEmpty();
    }

    [Fact]
    public void Load_RealData_EveryModuleHasDocsSearchWords()
    {
        var db = VehicleDatabase.LoadFrom(RealData);
        var b78 = db.Profiles.Single(p => p.Id == "citroen-c4-picasso-b78");
        b78.Modules.Should().OnlyContain(m => !string.IsNullOrWhiteSpace(m.DocsSearch));
        b78.Modules.Single(m => m.Id == "abs-esp").DocsSearch.Should().Be("ABS ESP");
    }
}
