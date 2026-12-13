using FluentAssertions;
using PsaScan.Core.LiveData;

namespace PsaScan.Core.Tests.LiveData;

public sealed class EcuSupplierMapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "psa-sup-" + Guid.NewGuid().ToString("N"));

    public EcuSupplierMapTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Null_modules_and_values_are_skipped()
    {
        File.WriteAllText(Path.Combine(_dir, "ecu-suppliers.json"),
            "{ \"engine\": { \"EDC17C10_BR2\": \"BOSCH\", \"SID807\": null }, \"gearbox\": null }");

        var map = EcuSupplierMap.Load(_dir);

        map.Keys.Should().Equal("engine");
        map["engine"].Should().Equal(new Dictionary<string, string> { ["EDC17C10_BR2"] = "BOSCH" });
    }

    [Fact]
    public void Missing_file_gives_an_empty_map() => EcuSupplierMap.Load(_dir).Should().BeEmpty();
}
