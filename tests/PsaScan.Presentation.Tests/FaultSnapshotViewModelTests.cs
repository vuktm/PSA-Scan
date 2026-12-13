using FluentAssertions;
using PsaScan.Core.LiveData;
using PsaScan.Core.Logging;
using PsaScan.Core.Transport;

namespace PsaScan.Presentation.Tests;

public class FaultSnapshotViewModelTests
{
    private const ushort EngineReq = 0x6A8, EngineResp = 0x688;
    private const string ChooseFirst = "Choose engine type in Live data first";

    /// <summary>Real B78 database, live simulator; the engine answers UDS with P2463 (like the demo).</summary>
    private static async Task<Rig> Scanned(bool modelKnown = true, Func<IDiagnosticChannel, IDiagnosticChannel>? wrap = null,
        bool gated = false)
    {
        var rig = new Rig(realDatabase: true, live: true, wrap: wrap, gated: gated);
        Add(rig, new byte[] { 0x10, 0x03 }, new byte[] { 0x50, 0x03 });
        Add(rig, new byte[] { 0x19, 0x02, 0x09 }, new byte[] { 0x59, 0x02, 0xFF, 0x24, 0x63, 0x00, 0x09 });
        if (modelKnown) rig.Settings.SetModel(Rig.Vin, "engine", "EDC17C10_BR2");
        await rig.Connection.ConnectCommand.ExecuteAsync(null);
        await rig.Faults.ScanAllCommand.ExecuteAsync(null);
        return rig;
    }

    private static void Add(Rig rig, byte[] q, byte[] a)
    {
        rig.Recording.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Request, EngineReq, q, null));
        rig.Recording.Add(new TrafficEntry(DateTimeOffset.UnixEpoch, TrafficDirection.Response, EngineResp, a, null));
    }

    private static FaultRowViewModel EngineFault(Rig rig) =>
        rig.Faults.Modules.Single(m => m.Module.Id == "engine").FaultRows.Single();

    [Fact]
    public async Task Engine_fault_rows_offer_a_snapshot_other_rows_do_not()
    {
        using var rig = await Scanned();
        var row = EngineFault(rig);
        row.Fault.Dtc.Code.Should().Be("P2463");
        row.IsEngineFault.Should().BeTrue();
        rig.Faults.ShowSnapshotCommand.CanExecute(row).Should().BeTrue();

        var other = rig.Faults.Modules.Where(m => m.Module.Id != "engine").SelectMany(m => m.FaultRows).ToList();
        other.Should().NotBeEmpty();
        other.Should().OnlyContain(r => !r.IsEngineFault);
        rig.Faults.ShowSnapshotCommand.CanExecute(other[0]).Should().BeFalse();
    }

    [Fact]
    public async Task Show_snapshot_lists_values_under_the_fault()
    {
        using var rig = await Scanned();
        var row = EngineFault(rig);
        var before = rig.Log.Entries.Count;

        await rig.Faults.ShowSnapshotCommand.ExecuteAsync(row);

        row.SnapshotStatus.Should().Be("Snapshot (stored when the fault appeared)");
        row.Snapshot.Should().HaveCount(9);
        row.Snapshot.Should().Contain(v => v.Name == "Engine speed" && v.Value == "2150 rpm");
        row.Snapshot.Should().Contain(v => v.Name == "Vehicle mileage when the fault appeared" && v.Value == "98765 km");
        row.Snapshot.Should().OnlyContain(v => v.IsUnverified);
        rig.Faults.IsBusy.Should().BeFalse();
        rig.Connection.IsOperationRunning.Should().BeFalse();

        var sent = rig.Log.Entries.Skip(before).Where(e => e.Direction == TrafficDirection.Request).ToList();
        sent.Select(e => Convert.ToHexString(e.Data)).Should().Equal("10C0", "21872463");
        sent.Should().OnlyContain(e => LiveRequestPlan.IsAllowed(e.Data) && e.CanId == EngineReq);
    }

    [Fact]
    public async Task Without_engine_type_the_button_says_choose_it_in_live_data()
    {
        using var rig = await Scanned(modelKnown: false);
        var row = EngineFault(rig);
        rig.Faults.ShowSnapshotCommand.CanExecute(row).Should().BeFalse();
        row.SnapshotTip.Should().Be(ChooseFirst);

        rig.Settings.SetModel(Rig.Vin, "engine", "EDC17C10_BR2");   // chosen on the Live data page

        rig.Faults.ShowSnapshotCommand.CanExecute(row).Should().BeTrue();
        row.SnapshotTip.Should().NotBe(ChooseFirst);
    }

    [Fact]
    public async Task No_snapshot_is_said_plainly_without_claiming_none_is_stored()
    {
        using var rig = await Scanned(wrap: ch => new RefuseSnapshots(ch));
        var row = EngineFault(rig);

        await rig.Faults.ShowSnapshotCommand.ExecuteAsync(row);

        row.SnapshotStatus.Should().Be("No snapshot (none stored or no answer)");
        row.Snapshot.Should().BeEmpty();
    }

    [Fact]
    public async Task Not_available_during_a_scan()
    {
        using var rig = await Scanned(gated: true);
        var row = EngineFault(rig);
        rig.Gate!.Hold = true;
        var running = rig.Faults.ScanAllCommand.ExecuteAsync(null);

        rig.Faults.ShowSnapshotCommand.CanExecute(row).Should().BeFalse();

        rig.Faults.CancelCommand.Execute(null);
        await running;
    }

    [Fact]
    public async Task Saved_report_includes_the_snapshot()
    {
        using var rig = await Scanned();
        await rig.Faults.ShowSnapshotCommand.ExecuteAsync(EngineFault(rig));

        await rig.Faults.SaveReportCommand.ExecuteAsync(null);

        var text = rig.Saver.Saved.Should().ContainSingle().Subject.Content;
        text.Should().Contain("P2463").And.Contain("Snapshot (unverified, from the public PSA-RE list):")
            .And.Contain("Engine speed: 2150 rpm");
    }

    [Fact]
    public async Task Rescan_drops_old_snapshots()
    {
        using var rig = await Scanned();
        await rig.Faults.ShowSnapshotCommand.ExecuteAsync(EngineFault(rig));
        await rig.Faults.ScanAllCommand.ExecuteAsync(null);

        EngineFault(rig).Snapshot.Should().BeEmpty();
        await rig.Faults.SaveReportCommand.ExecuteAsync(null);
        rig.Saver.Saved.Single().Content.Should().NotContain("Snapshot");
    }

    [Fact]
    public async Task Adapter_lost_while_reading_surfaces_disconnect()
    {
        FlakyChannel? flaky = null;
        using var rig = await Scanned(wrap: ch => flaky = new FlakyChannel(ch));
        flaky!.DisconnectAfter = 0;

        await rig.Faults.ShowSnapshotCommand.ExecuteAsync(EngineFault(rig));

        rig.Connection.IsConnected.Should().BeFalse();
        rig.Faults.Status.Should().Be("Snapshot not read – adapter disconnected");
    }

    /// <summary>Refuses every 21 87 request, like an ECU with no snapshot.</summary>
    private sealed class RefuseSnapshots : IDiagnosticChannel
    {
        private readonly IDiagnosticChannel _inner;
        public RefuseSnapshots(IDiagnosticChannel inner) => _inner = inner;
        public string Description => _inner.Description;
        public bool IsOpen => _inner.IsOpen;
        public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct) =>
            request.Length >= 2 && request[0] == 0x21 && request[1] == 0x87
                ? Task.FromResult(new byte[] { 0x7F, 0x21, 0x12 })
                : _inner.SendAsync(requestId, responseId, request, timeout, ct);
    }
}
