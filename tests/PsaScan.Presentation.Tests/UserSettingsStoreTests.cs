using FluentAssertions;
using PsaScan.Presentation.Settings;

namespace PsaScan.Presentation.Tests;

public class UserSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "psascan-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public void Round_trips()
    {
        var s = new UserSettingsStore(_dir);
        s.SetModel("VIN1", "engine", "EDC17C10_BR2");
        s.SetChecked("obd.010C", true);
        s.SetChecked("obd.0105", true);
        s.SetChecked("obd.0105", false);

        var again = new UserSettingsStore(_dir);
        again.ModelFor("VIN1", "engine").Should().Be("EDC17C10_BR2");
        again.ModelFor("VIN2", "engine").Should().BeNull();
        again.IsChecked("obd.010C").Should().BeTrue();
        again.IsChecked("obd.0105").Should().BeFalse();
        again.CheckedReadings.Should().Equal("obd.010C");
    }

    [Fact]
    public void Corrupt_file_starts_empty_and_keeps_bad_copy()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{ not json");
        var s = new UserSettingsStore(_dir);
        s.CheckedReadings.Should().BeEmpty();
        File.ReadAllText(Path.Combine(_dir, "settings.json.bad")).Should().Be("{ not json");
        s.SetChecked("x", true);
        new UserSettingsStore(_dir).IsChecked("x").Should().BeTrue();
    }

    [Fact]
    public void Write_is_atomic()
    {
        var s = new UserSettingsStore(_dir);
        for (var i = 0; i < 20; i++) s.SetChecked("r" + i, true);
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().Equal("settings.json");
    }

    [Fact]
    public void Concurrent_calls_do_not_lose_data()
    {
        var s = new UserSettingsStore(_dir);
        Parallel.For(0, 40, i => s.SetChecked("r" + i, true));
        new UserSettingsStore(_dir).CheckedReadings.Should().HaveCount(40);
    }
}
