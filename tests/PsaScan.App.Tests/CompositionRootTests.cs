using Avalonia.Headless.XUnit;
using PsaScan.App.Converters;
using PsaScan.Core.Database;
using System.Globalization;

namespace PsaScan.App.Tests;

public class CompositionRootTests
{
    [Fact]
    public void Build_WiresDocsPage_AndItsDataFilesSitBesideTheApp()
    {
        // Paths are case-sensitive on Linux/macOS: these are the exact names CompositionRoot uses.
        File.Exists(Path.Combine(TestShell.DataRoot, "docs", "search-rules.json")).Should().BeTrue();
        File.Exists(Path.Combine(TestShell.DataRoot, "dtc", "generic.json")).Should().BeTrue();
        File.Exists(Path.Combine(TestShell.DataRoot, "dtc", "sae-p0.json")).Should().BeTrue();
        File.Exists(Path.Combine(TestShell.DataRoot, "dtc", "sae-extra.json")).Should().BeTrue();

        var shell = TestShell.Build();

        shell.Docs.Should().NotBeNull();
        shell.NavItems.Single(n => n.Title == "Docs").IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task Build_WiresLiveData_WithSettingsInTheGivenFolder()
    {
        var user = Path.Combine(Path.GetTempPath(), "psascan-cr-user-" + Guid.NewGuid().ToString("N"));
        try
        {
            var shell = CompositionRoot.Build(TestShell.DataRoot, new NullFileSaver(), _ => Task.FromResult(false),
                a => a(), () => Array.Empty<string>(), userFolder: user);

            shell.NavItems.Single(n => n.Title == "Live data").IsEnabled.Should().BeTrue();
            shell.LiveData.PresetNames.Should().Equal("Basics", "DPF", "Injectors");
            File.Exists(Path.Combine(user, "settings.json")).Should().BeTrue();
            Directory.Exists(Path.Combine(user, "recordings")).Should().BeFalse("the recordings folder is made when recording starts");

            await shell.LiveData.ApplyPresetCommand.ExecuteAsync("Basics");
            shell.LiveData.Rows.Should().HaveCount(7);
            await shell.LiveData.OpenReplayCommand.ExecuteAsync(null); // no picker yet: nothing happens
            shell.LiveData.Replay.Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(user)) Directory.Delete(user, recursive: true);
        }
    }

    [Fact]
    public void Build_Throws_WhenDocsSearchRulesAreMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "psascan-cr-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(TestShell.DataRoot, root);
            File.Delete(Path.Combine(root, "docs", "search-rules.json"));

            var build = () => CompositionRoot.Build(root, new NullFileSaver(), _ => Task.FromResult(false),
                a => a(), () => Array.Empty<string>(), userFolder: TestShell.UserFolder);

            build.Should().Throw<DatabaseException>();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Needs the Avalonia platform (the icons are parsed geometries): as a plain [Fact] run before any
    // [AvaloniaFact], the converter's type initializer failed and broke every later test that shows the sidebar.
    [AvaloniaFact]
    public void NavIcons_EveryPageHasItsOwnIcon()
    {
        var converter = new NavIconConverter();
        var fallback = converter.Convert("no such page", typeof(object), null, CultureInfo.InvariantCulture);
        var shell = TestShell.Build();
        foreach (var item in shell.NavItems)
            converter.Convert(item.Title, typeof(object), null, CultureInfo.InvariantCulture)
                .Should().NotBeSameAs(fallback, $"the {item.Title} page needs a sidebar icon");
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to));
    }
}
