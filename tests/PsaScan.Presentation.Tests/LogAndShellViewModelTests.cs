using FluentAssertions;
using PsaScan.Core.Logging;
using PsaScan.Presentation;

namespace PsaScan.Presentation.Tests;

public class LogAndShellViewModelTests
{
    [Fact]
    public async Task Log_ShowsEntriesAsTheyArrive()
    {
        using var rig = new Rig();
        rig.LogVm.Entries.Should().BeEmpty();

        rig.Log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Info, 0, Array.Empty<byte>(), "hello"));

        rig.LogVm.Entries.Should().ContainSingle().Which.Note.Should().Be("hello");

        await rig.LogVm.SaveCommand.ExecuteAsync(null);
        rig.Saver.Saved.Should().ContainSingle().Which.Name.Should().MatchRegex(@"^psa-scan-log-\d{8}-\d{4}\.json$");
        rig.Saver.Saved[0].Content.Should().Be(rig.Log.ToJson());

        rig.LogVm.Dispose();
        rig.Log.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Info, 0, Array.Empty<byte>(), "later"));
        rig.LogVm.Entries.Should().HaveCount(1);
    }

    [Fact]
    public void Shell_LaterFeaturesDisabled()
    {
        using var rig = new Rig();
        var shell = new ShellViewModel(rig.Connection, rig.Faults, rig.LogVm, new DocsViewModel(rig.Connection), rig.LiveData);

        shell.NavItems.Select(n => n.Title).Should().Equal("Vehicle", "Faults", "Live data", "Coding", "Service", "Docs", "Log", "Settings");
        shell.NavItems.Single(n => n.Title == "Live data").Should().Be(new NavItem("Live data", true, null));
        shell.LiveData.Should().BeSameAs(rig.LiveData);
        foreach (var t in new[] { "Coding", "Service" })
        {
            var item = shell.NavItems.Single(n => n.Title == t);
            item.IsEnabled.Should().BeFalse();
            item.ToolTip.Should().Be("Coming in a later version");
        }
        shell.NavItems.Where(n => n.IsEnabled).Should().HaveCount(6);
    }

    private sealed class OddSaver : IFileSaver
    {
        public bool Throw;
        public Task<bool> SaveTextAsync(string suggestedFileName, string content) =>
            Throw ? throw new IOException("disk full") : Task.FromResult(false);
    }

    [Fact]
    public async Task LogSave_Failure_ShowsStatus()
    {
        var saver = new OddSaver { Throw = true };
        using var vm = new LogViewModel(new TrafficLog(), saver, a => a());
        await vm.SaveCommand.ExecuteAsync(null);
        vm.Status.Should().Be("Could not save the log: disk full");
    }

    [Fact]
    public async Task LogSave_Declined_ShowsNotSaved()
    {
        using var vm = new LogViewModel(new TrafficLog(), new OddSaver(), a => a());
        await vm.SaveCommand.ExecuteAsync(null);
        vm.Status.Should().Be("Log not saved");
    }

    [Fact]
    public async Task LogSave_Success_ShowsSaved()
    {
        using var rig = new Rig();
        await rig.LogVm.SaveCommand.ExecuteAsync(null);
        rig.LogVm.Status.Should().Be("Log saved");
    }
}
