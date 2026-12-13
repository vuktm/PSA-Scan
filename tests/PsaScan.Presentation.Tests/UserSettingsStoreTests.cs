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

    // ---- I/O failures: the app must start and never crash from settings I/O ---------------------------

    /// <summary>File-system seam that fails on demand.</summary>
    private sealed class FailingFiles : SettingsFiles
    {
        public Exception? ReadError, WriteError, CreateError;
        public override void CreateDirectory(string path) { if (CreateError is not null) throw CreateError; base.CreateDirectory(path); }
        public override string ReadAllText(string path) => ReadError is not null ? throw ReadError : base.ReadAllText(path);
        public override void WriteAllText(string path, string text) { if (WriteError is not null) throw WriteError; base.WriteAllText(path, text); }
    }

    [Fact]
    public void Folder_that_is_a_file_starts_with_defaults_and_keeps_changes_in_memory()
    {
        File.WriteAllText(_dir, "not a folder"); // the settings "folder" is a file: nothing can be created in it
        try
        {
            var s = new UserSettingsStore(_dir);
            s.CheckedReadings.Should().BeEmpty();
            s.AutoRecordOnFault.Should().BeFalse();

            var failures = new List<string>();
            s.SaveFailed += (_, m) => failures.Add(m);
            s.SetChecked("x", true);
            s.SetModel("VIN1", "engine", "M");
            s.AutoRecordOnFault = true;

            s.IsChecked("x").Should().BeTrue("the change stays in memory");
            s.ModelFor("VIN1", "engine").Should().Be("M");
            s.AutoRecordOnFault.Should().BeTrue();
            s.LastSaveError.Should().StartWith("Settings couldn't be saved: ");
        }
        finally { File.Delete(_dir); }
    }

    [Fact]
    public void Unreadable_file_starts_with_defaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"Checked\":[\"x\"]}");
        foreach (var error in new Exception[] { new IOException("locked"), new UnauthorizedAccessException("denied") })
        {
            var s = new UserSettingsStore(_dir, new FailingFiles { ReadError = error });
            s.IsChecked("x").Should().BeFalse();
            s.TakeStartupProblem().Should().Be($"Settings couldn't be read: {error.Message}");
            s.TakeStartupProblem().Should().BeNull("one-shot");
        }
        new UserSettingsStore(_dir).IsChecked("x").Should().BeTrue("the file was not overwritten with defaults");
    }

    [Fact]
    public void Failed_save_keeps_memory_reports_once_and_retries_on_next_change()
    {
        var files = new FailingFiles();
        var s = new UserSettingsStore(_dir, files);
        var failures = new List<string>();
        s.SaveFailed += (_, m) => failures.Add(m);

        foreach (var error in new Exception[] { new IOException("disk full"), new UnauthorizedAccessException("read-only") })
        {
            files.WriteError = error;
            s.SetChecked("a" + error.GetType().Name, true);
            s.SetChecked("b" + error.GetType().Name, true);
            s.IsChecked("a" + error.GetType().Name).Should().BeTrue();
            s.LastSaveError.Should().Be($"Settings couldn't be saved: {error.Message}");
            files.WriteError = null;
            s.SetChecked("c", !s.IsChecked("c")); // the retry on the next change saves everything
            s.LastSaveError.Should().BeNull();
        }

        failures.Should().Equal("Settings couldn't be saved: disk full", "Settings couldn't be saved: read-only");
        var again = new UserSettingsStore(_dir);
        again.IsChecked("aIOException").Should().BeTrue();
        again.IsChecked("bUnauthorizedAccessException").Should().BeTrue();
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().Equal("settings.json");
    }

    [Fact]
    public void Failed_first_save_is_a_startup_problem()
    {
        var s = new UserSettingsStore(_dir, new FailingFiles { CreateError = new UnauthorizedAccessException("no access") });
        s.TakeStartupProblem().Should().Be("Settings couldn't be saved: no access");
        s.TakeStartupProblem().Should().BeNull();
    }
}
