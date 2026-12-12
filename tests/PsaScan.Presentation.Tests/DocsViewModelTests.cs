using FluentAssertions;
using PsaScan.Core.Database;
using PsaScan.Core.Protocols;
using PsaScan.Core.Scanning;

namespace PsaScan.Presentation.Tests;

public class DocsViewModelTests
{
    private static string RealData => Path.Combine(AppContext.BaseDirectory, "data");

    [Fact]
    public async Task Connect_ReadsVin_OpensItsDocs()
    {
        using var rig = new Rig();
        var docs = new DocsViewModel(rig.Connection);
        var seen = new List<DocsNavigation>();
        docs.NavigationRequested += (_, n) => seen.Add(n);

        await rig.Connection.ConnectCommand.ExecuteAsync(null);

        docs.Vin.Should().Be(Rig.Vin);
        seen.Should().ContainSingle().Which.Should().Be(new DocsNavigation(Rig.Vin, null));
        docs.LastNavigation.Should().Be(new DocsNavigation(Rig.Vin, null));
        docs.Hint.Should().Contain(Rig.Vin);
    }

    [Fact]
    public void NoVin_HintSaysPickTheCar()
    {
        using var rig = new Rig();
        var docs = new DocsViewModel(rig.Connection);
        docs.Vin.Should().BeNull();
        docs.Hint.Should().Contain("pick your car");
    }

    [Fact]
    public async Task ClickingAFaultCode_SwitchesToDocsAndSearches()
    {
        using var rig = new Rig(rules: DocsSearchRules.Load(Path.Combine(RealData, "docs", "search-rules.json")));
        var docs = new DocsViewModel(rig.Connection);
        var shell = new ShellViewModel(rig.Connection, rig.Faults, rig.LogVm, docs, rig.LiveData);
        await rig.Connection.ConnectCommand.ExecuteAsync(null);
        await rig.Faults.ScanAllCommand.ExecuteAsync(null);

        var row = rig.Faults.Modules.First(m => m.Faults.Count > 0);
        var fault = row.Faults[0];
        DocsNavigation? last = null;
        docs.NavigationRequested += (_, n) => last = n;

        row.OpenDocsCommand.Execute(fault);

        shell.SelectedNav.Title.Should().Be("Docs");
        docs.Lookup.Should().NotBeNull();
        docs.Lookup!.Code.Should().Be(fault.Dtc.Code);
        docs.Lookup.ModuleName.Should().Be(row.Name);
        last.Should().Be(new DocsNavigation(Rig.Vin, docs.Lookup.SearchText));
        docs.LookupText.Should().Contain(fault.Dtc.Code);

        docs.ClearLookupCommand.Execute(null);
        docs.Lookup.Should().BeNull();
        docs.LookupText.Should().BeEmpty();
    }

    [Fact]
    public void FaultWithoutRules_SearchesModuleWordsThenName()
    {
        var rules = DocsSearchRules.Empty;
        var withWords = new ModuleDefinition("abs-esp", "ABS / ESP", ProtocolKind.Auto, 0x6AD, 0x68D, 500, false, "t",
            new Dictionary<string, string>(), "ABS ESP");
        var without = withWords with { DocsSearch = null };
        rules.For("No description yet", withWords).Should().Be("ABS ESP");
        rules.For(null, without).Should().Be("ABS / ESP");
    }

    [Fact]
    public void RealRules_LinkCommonFaultsToParts()
    {
        var rules = DocsSearchRules.Load(Path.Combine(RealData, "docs", "search-rules.json"));
        var engine = new ModuleDefinition("engine", "Engine (ECU)", ProtocolKind.Auto, 0x6A8, 0x688, 500, false, "t",
            new Dictionary<string, string>(), "engine ECU");
        rules.For("Glow plug circuit fault", engine).Should().Be("pre-heater plug");
        rules.For("Diesel particulate filter clogged with soot", engine).Should().Be("particle filter");
        rules.For("Exhaust gas recirculation (EGR) flow too low", engine).Should().Be("EGR");
        rules.For("Left front wheel speed sensor circuit", engine).Should().Be("wheel speed sensor");
        rules.For("Lost communication with the ABS/ESP module", engine).Should().Be("ABS ESP");
        rules.For("Something nobody has a rule for", engine).Should().Be("engine ECU");
    }
}
