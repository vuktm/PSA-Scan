using System.Text.RegularExpressions;
using FluentAssertions;
using PsaScan.Core.Logging;

namespace PsaScan.Presentation.Tests;

public class FaultsViewModelTests
{
    private static async Task<Rig> Connected(bool gated = false)
    {
        var rig = new Rig(gated: gated);
        await rig.Connection.ConnectCommand.ExecuteAsync(null);
        return rig;
    }

    [Fact]
    public async Task ScanAll_FillsRowsFromScanner()
    {
        using var rig = await Connected();
        rig.Faults.Modules.Select(m => m.StatusText).Should().AllBe("Waiting…");

        await rig.Faults.ScanAllCommand.ExecuteAsync(null);

        var bsi = rig.Faults.Modules.Single(m => m.Name == "BSI");
        bsi.StatusText.Should().Be("1 fault(s)");
        bsi.FaultCount.Should().Be(1);
        bsi.Faults.Should().HaveCount(1);
        bsi.IsUnverified.Should().BeFalse();
        var abs = rig.Faults.Modules.Single(m => m.Name == "ABS");
        abs.StatusText.Should().Be("No faults");
        abs.IsUnverified.Should().BeTrue();
        rig.Faults.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task ClearSelected_DeclinedConfirm_SendsNothing()
    {
        using var rig = await Connected();
        rig.ConfirmAnswer = false;
        rig.Faults.Modules[0].IsSelected = true;
        var before = rig.Log.Entries.Count;

        await rig.Faults.ClearSelectedCommand.ExecuteAsync(null);

        rig.Confirms.Should().ContainSingle().Which.Should().Be("Clear fault codes from BSI? Codes come back if the fault is still there.");
        rig.Log.Entries.Count.Should().Be(before);
    }

    [Fact]
    public async Task ClearSelected_Confirmed_ClearsAndRescansThatRow()
    {
        using var rig = await Connected();
        rig.Faults.Modules[0].IsSelected = true;

        await rig.Faults.ClearSelectedCommand.ExecuteAsync(null);

        rig.Log.Entries.Should().Contain(e => e.Direction == TrafficDirection.Request && e.Data.SequenceEqual(new byte[] { 0x14, 0xFF, 0xFF, 0xFF }));
        rig.Faults.Modules[0].StatusText.Should().NotBe("Waiting…");
    }

    [Fact]
    public async Task ClearAll_AsksWithFixedMessage()
    {
        using var rig = await Connected();
        rig.ConfirmAnswer = false;
        await rig.Faults.ClearAllCommand.ExecuteAsync(null);
        rig.Confirms.Should().ContainSingle().Which.Should().Be("Clear fault codes from all modules? Codes come back if the fault is still there.");
    }

    [Fact]
    public async Task Commands_DisabledWhileBusy_AndCancelWorks()
    {
        using var rig = await Connected(gated: true);
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeTrue();

        rig.Gate!.Hold = true;
        var running = rig.Faults.ScanAllCommand.ExecuteAsync(null);

        rig.Faults.IsBusy.Should().BeTrue();
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeFalse();
        rig.Faults.ClearAllCommand.CanExecute(null).Should().BeFalse();
        rig.Faults.ClearSelectedCommand.CanExecute(null).Should().BeFalse();
        rig.Faults.SaveReportCommand.CanExecute(null).Should().BeFalse();
        rig.Faults.CancelCommand.CanExecute(null).Should().BeTrue();

        rig.Faults.CancelCommand.Execute(null);
        await running;

        rig.Faults.IsBusy.Should().BeFalse();
        rig.Faults.Status.Should().Be("Cancelled");
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task ScanAll_NotConnected_Disabled()
    {
        using var rig = new Rig();
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeFalse();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task SaveReport_WritesReportViaSaver()
    {
        using var rig = await Connected();
        await rig.Faults.ScanAllCommand.ExecuteAsync(null);

        await rig.Faults.SaveReportCommand.ExecuteAsync(null);

        var saved = rig.Saver.Saved.Should().ContainSingle().Subject;
        saved.Name.Should().MatchRegex(@"^psa-scan-report-\d{8}-\d{4}\.txt$");
        saved.Content.Should().Contain("VIN: " + Rig.Vin).And.Contain("BSI").And.Contain("1 fault(s)");
    }

    [Fact]
    public async Task SaveReport_ListsReadingsCheckedOnThisCar()
    {
        using var rig = await Connected();
        await rig.Faults.ScanAllCommand.ExecuteAsync(null);
        var id = Rig.LiveCatalog.Standard.First().Id;
        rig.Settings.SetChecked(id, true);

        await rig.Faults.SaveReportCommand.ExecuteAsync(null);

        var text = rig.Saver.Saved.Should().ContainSingle().Subject.Content;
        text.Should().Contain("Readings checked on this car").And.Contain(id).And.NotContain("None yet");
    }

    [Fact]
    public async Task Disconnect_DisabledMidScan()
    {
        using var rig = await Connected(gated: true);
        rig.Gate!.Hold = true;
        var running = rig.Faults.ScanAllCommand.ExecuteAsync(null);

        rig.Connection.DisconnectCommand.CanExecute(null).Should().BeFalse();
        rig.Connection.CanSelectVehicle.Should().BeFalse();

        rig.Faults.CancelCommand.Execute(null);
        await running;
        rig.Connection.DisconnectCommand.CanExecute(null).Should().BeTrue();
        rig.Connection.CanSelectVehicle.Should().BeTrue();
    }

    [Fact]
    public async Task CloseMidScan_CancelsScan_AndLeavesNoStaleResults()
    {
        using var rig = await Connected(gated: true);
        rig.Gate!.Hold = true;
        var running = rig.Faults.ScanAllCommand.ExecuteAsync(null);

        await rig.Connection.CloseConnectionAsync();
        await running;

        rig.Faults.Status.Should().Be("Cancelled");
        rig.Faults.IsBusy.Should().BeFalse();
        rig.Connection.IsConnected.Should().BeFalse();
        rig.Faults.SaveReportCommand.CanExecute(null).Should().BeFalse();
        rig.Faults.Modules.Select(m => m.StatusText).Should().AllBe("Waiting…");
    }

    [Fact]
    public async Task AdapterLostMidScan_SurfacesDisconnect_AndAllowsReconnect()
    {
        Rig? rig = null;
        FlakyChannel? flaky = null;
        rig = new Rig(factory: _ => flaky = new FlakyChannel(new PsaScan.Core.Transport.Simulator.SimulatorChannel(rig!.Recording)));
        using var _ = rig;
        await rig.Connection.ConnectCommand.ExecuteAsync(null);
        flaky!.DisconnectAfter = 2;                       // VIN read + BSI session start, then unplugged

        await rig.Faults.ScanAllCommand.ExecuteAsync(null);

        rig.Faults.Status.Should().Be("Scan stopped – adapter disconnected");
        rig.Connection.IsConnected.Should().BeFalse();
        rig.Connection.Channel.Should().BeNull();
        rig.Connection.Status.Should().Be("Adapter disconnected – reconnect");
        rig.Connection.ConnectCommand.CanExecute(null).Should().BeTrue();
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task ScanCommands_DisabledWhileAnotherOperationRuns()
    {
        using var rig = await Connected();
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeTrue();

        // An adapter test is an operation on the connection: the scan commands must wait for it.
        using (rig.Connection.BeginOperation())
        {
            rig.Faults.ScanAllCommand.CanExecute(null).Should().BeFalse();
            rig.Faults.ClearAllCommand.CanExecute(null).Should().BeFalse();
            rig.Faults.ClearSelectedCommand.CanExecute(null).Should().BeFalse();
        }
        rig.Faults.ScanAllCommand.CanExecute(null).Should().BeTrue();
    }
}
