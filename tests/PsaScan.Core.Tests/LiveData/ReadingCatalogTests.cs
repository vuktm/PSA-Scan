using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.LiveData;

namespace PsaScan.Core.Tests.LiveData;

public class ReadingCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psascan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");
    private static string RealVehicle => Path.Combine(RealData, "vehicles", "citroen-c4-picasso-b78");

    private static string Reading(string id, string bits = "1.7-1.0", string service = "uds22", string identifier = "\"0x1234\"") =>
        $$$"""
        { "id":"{{{id}}}","name":"R {{{id}}}","group":"Test","service":"{{{service}}}","identifier":{{{identifier}}},
          "recordLength":1,"verified":false,"notes":null,
          "params":[{"name":"p","displayName":"P","bits":"{{{bits}}}","type":"uint","factor":1,"offset":0,"units":"x","values":{"0x00":"Off","1":"On"}}] }
        """;

    private string WriteModel(string module, string model, params string[] readings)
    {
        var dir = Path.Combine(_root, "vehicle", "readings", module);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, model + ".json");
        File.WriteAllText(file,
            $$$"""{ "moduleId":"{{{module}}}","ecuModel":"{{{model}}}","source":"test","readings":[{{{string.Join(",", readings)}}}],"identification":[] }""");
        return file;
    }

    private ReadingCatalog LoadFixture() => ReadingCatalog.Load(RealData, Path.Combine(_root, "vehicle"));

    private ReadingDefinition Std(string id) => ReadingCatalog.Load(RealData, RealVehicle).Find(id)!;

    [Fact]
    public void Loads_standard_pids()
    {
        var rpm = Std("obd.010C");
        rpm.Service.Should().Be(ReadingService.Obd01);
        rpm.Identifier.Should().Be(0x0C);
        rpm.RecordLength.Should().Be(2);
        rpm.Params.Should().ContainSingle().Which.Should().Match<ReadingParam>(p =>
            p.Bits == "1.7-2.0" && p.Factor == 0.25 && p.Units == "rpm");

        Std("obd.0105").Params[0].Offset.Should().Be(-40);
        // Rail pressure in bar (SAE J1979): 0x23 / 0x59 are 10 kPa = 0.1 bar per bit, 0x22 is 0.079 kPa = 0.00079 bar.
        var rail = Std("obd.0123").Params[0];
        (rail.Factor, rail.Units).Should().Be((0.1, "bar"));
        var rel = Std("obd.0122").Params[0];
        (rel.Factor, rel.Units).Should().Be((0.00079, "bar"));
        var abs = Std("obd.0159").Params[0];
        (abs.Factor, abs.Units).Should().Be((0.1, "bar"));
        ReadingDecoder.Decode(Std("obd.0123"), new byte[] { 0x2E, 0xE0 }).Number.Should().BeApproximately(1200, 1e-9, "12000 × 0.1 bar");
        var volt = Std("obd.0142").Params[0];
        (volt.Factor, volt.Units).Should().Be((0.001, "V"));
    }

    [Fact]
    public void Standard_readings_are_engine_module_and_verified()
    {
        var catalog = ReadingCatalog.Load(RealData, RealVehicle);
        catalog.Standard.Should().HaveCount(22);
        catalog.Standard.Should().OnlyContain(r => r.ModuleId == "engine" && r.EcuModel == null && r.Verified);
        catalog.Standard.Select(r => r.Id).Should().OnlyHaveUniqueItems();
        catalog.Standard.Where(r => r.Group == "Fuel").Select(r => r.Id)
            .Should().BeEquivalentTo("obd.0122", "obd.0123", "obd.0159");
    }

    [Fact]
    public void Generated_b78_data_loads()
    {
        var catalog = ReadingCatalog.Load(RealData, RealVehicle);

        catalog.ModelsFor("engine").Should().Contain("EDC17C10_BR2");
        var edc = catalog.For("engine", "EDC17C10_BR2").Where(r => r.EcuModel == "EDC17C10_BR2").ToList();
        edc.Should().Contain(r => System.Text.RegularExpressions.Regex.IsMatch(r.Name, "soot",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        edc.Count(r => r.Name.StartsWith("Correction of injector flow rate cylinder", StringComparison.Ordinal))
            .Should().Be(4);
        edc.Should().OnlyContain(r => !r.Verified && r.Service == ReadingService.Kwp21);
        edc.Should().NotContain(r => r.Identifier == 0x87);
        catalog.Identification("engine").Should().NotBeEmpty();
        catalog.ModelsFor("bsi").Should().Equal("BSI2010");
        catalog.For("bsi", "BSI2010").Should().NotBeEmpty().And.OnlyContain(r => r.Service == ReadingService.Uds22);
    }

    [Fact]
    public void Missing_readings_folder_is_fine()
    {
        var catalog = ReadingCatalog.Load(RealData, Path.Combine(_root, "nothing"));
        catalog.ModelsFor("engine").Should().BeEmpty();
        catalog.For("engine", null).Should().HaveCount(22);
    }

    [Fact]
    public void Loads_generated_model_file_from_fixture()
    {
        WriteModel("engine", "EDC17C10_BR2", Reading("psa.engine.test", identifier: "4660"));
        var catalog = LoadFixture();

        catalog.ModelsFor("engine").Should().Equal("EDC17C10_BR2");
        var r = catalog.Find("psa.engine.test")!;
        r.ModuleId.Should().Be("engine");
        r.EcuModel.Should().Be("EDC17C10_BR2");
        r.Identifier.Should().Be(0x1234);
        r.Service.Should().Be(ReadingService.Uds22);
        r.Verified.Should().BeFalse();
        r.Params[0].Values.Should().Contain(new KeyValuePair<long, string>(0, "Off")).And.ContainKey(1);
    }

    [Fact]
    public void For_engine_returns_standard_then_model_readings()
    {
        WriteModel("engine", "M1", Reading("psa.engine.a"));
        var list = LoadFixture().For("engine", "M1");
        list.Should().HaveCount(23);
        list.Take(22).Should().OnlyContain(r => r.Id.StartsWith("obd."));
        list[22].Id.Should().Be("psa.engine.a");
    }

    [Fact]
    public void For_other_module_returns_only_model_readings()
    {
        WriteModel("bsi", "BSI2010", Reading("psa.bsi.a"));
        var catalog = LoadFixture();
        catalog.For("bsi", "BSI2010").Select(r => r.Id).Should().Equal("psa.bsi.a");
        catalog.For("bsi", null).Should().BeEmpty();
        catalog.For("bsi", "OTHER").Should().BeEmpty();
    }

    [Fact]
    public void For_engine_without_model_returns_standard_only()
    {
        WriteModel("engine", "M1", Reading("psa.engine.a"));
        LoadFixture().For("engine", null).Should().HaveCount(22).And.OnlyContain(r => r.Id.StartsWith("obd."));
    }

    [Fact]
    public void Duplicate_reading_id_throws()
    {
        WriteModel("engine", "M1", Reading("psa.engine.a"), Reading("psa.engine.a"));
        FluentActions.Invoking(LoadFixture).Should().Throw<DatabaseException>().WithMessage("*duplicate*psa.engine.a*");
    }

    [Fact]
    public void Id_clashing_with_standard_reading_throws()
    {
        WriteModel("engine", "M1", Reading("obd.010C"));
        FluentActions.Invoking(LoadFixture).Should().Throw<DatabaseException>().WithMessage("*duplicate*");
    }

    [Fact]
    public void Unknown_service_throws()
    {
        WriteModel("engine", "M1", Reading("psa.engine.a", service: "uds99"));
        FluentActions.Invoking(LoadFixture).Should().Throw<DatabaseException>().WithMessage("*unknown service*uds99*");
    }

    [Theory]
    [InlineData("9.8-10.0")]
    [InlineData("0.7-1.0")]
    [InlineData("2.7-1.0")]
    [InlineData("abc")]
    public void Bad_bits_notation_throws(string bits)
    {
        WriteModel("engine", "M1", Reading("psa.engine.a", bits));
        FluentActions.Invoking(LoadFixture).Should().Throw<DatabaseException>().WithMessage("*bits*");
    }

    [Theory]
    [InlineData("1.7")]
    [InlineData("3.7-n.0")]
    [InlineData("1.7-2.0")]
    public void Valid_bits_notation_loads(string bits)
    {
        WriteModel("engine", "M1", Reading("psa.engine.a", bits));
        LoadFixture().Find("psa.engine.a")!.Params[0].Bits.Should().Be(bits);
    }

    [Fact]
    public void Invalid_json_throws_with_file_name()
    {
        var file = WriteModel("engine", "M1");
        File.WriteAllText(file, "{ not json");
        FluentActions.Invoking(LoadFixture).Should().Throw<DatabaseException>().Which.File.Should().Be(file);
    }
}
