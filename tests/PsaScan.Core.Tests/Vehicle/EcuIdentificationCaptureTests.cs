using PsaScan.Core.Logging;
using PsaScan.Core.Tests.Fakes;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Elm327;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Core.Vehicle;

namespace PsaScan.Core.Tests.Vehicle;

public class EcuIdentificationCaptureTests
{
    [Theory]
    [InlineData(0x6A8, 0x688, "14FFFFFF")]
    [InlineData(0x6A8, 0x688, "1003")]
    [InlineData(0x6A8, 0x688, "2EF0FE00")]
    [InlineData(0x6A8, 0x688, "31010000")]
    [InlineData(0x6A8, 0x688, "22F0FE00")]
    [InlineData(0x6A8, 0x688, "22F190")]
    [InlineData(0x6A8, 0x689, "22F0FE")]
    [InlineData(0x7DF, 0x7E8, "0902")]
    [InlineData(0x7E0, 0x688, "0902")]
    public async Task Gate_rejects_unspecified_payloads_and_routes_before_transport(int tx, int rx, string hex)
    {
        var adapter = new ThrowingChannel(new SimulatorChannel(new TrafficLog()));
        await using var channel = new EcuIdentificationCapture.ReadOnlyChannel(adapter);
        await channel.OpenAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await channel.SendAsync((ushort)tx, (ushort)rx, Convert.FromHexString(hex),
                TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Empty(adapter.Sent);
    }

    [Theory]
    [InlineData("62 F0 FE 01", EcuCaptureOutcome.UnresolvedEcu)]
    [InlineData("7F 22 31", EcuCaptureOutcome.NegativeResponse)]
    [InlineData("62 F0 FE", EcuCaptureOutcome.UnexpectedResponse)]
    [InlineData("62 F1 90 01", EcuCaptureOutcome.UnexpectedResponse)]
    [InlineData("NO DATA", EcuCaptureOutcome.NoResponse)]
    public async Task Elm_transport_sends_only_two_reads_and_retains_available_evidence(string reply, EcuCaptureOutcome outcome)
    {
        var stream = new ScriptedByteStream().InitOk("Synthetic ELM");
        for (var i = 0; i < 6; i++) stream.Reply("OK");
        stream.Reply("NO DATA"); // An unavailable VIN does not prevent the independent identification read.
        for (var i = 0; i < 5; i++) stream.Reply("OK");
        stream.Reply(reply);
        var log = new TrafficLog();

        var result = await EcuIdentificationCapture.RunAsync(new Elm327Channel(stream, TimeSpan.Zero), log, CancellationToken.None);

        Assert.Equal(outcome, result.Outcome);
        Assert.False(result.VinRead);
        Assert.Equal(new[]
        {
            "ATZ\r", "ATE0\r", "ATL0\r", "ATS1\r", "ATH0\r", "ATCAF1\r", "ATSP6\r", "ATAT1\r", "ATI\r",
            "ATSH 7E0\r", "ATCRA 7E8\r", "ATFCSH 7E0\r", "ATFCSD 30 00 00\r", "ATFCSM1\r", "ATST FA\r", "0902\r",
            "ATSH 6A8\r", "ATCRA 688\r", "ATFCSH 6A8\r", "ATFCSD 30 00 00\r", "ATFCSM1\r", "22F0FE\r"
        }, stream.Writes);
        var response = log.Entries.Last();
        if (outcome == EcuCaptureOutcome.NoResponse)
        {
            Assert.Equal(TrafficDirection.Error, response.Direction);
            Assert.Equal((ushort)0x6A8, response.CanId);
        }
        else
        {
            Assert.Equal(TrafficDirection.Response, response.Direction);
            Assert.Equal((ushort)0x688, response.CanId);
            Assert.Equal(Convert.FromHexString(reply.Replace(" ", "")), response.Data);
        }
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Elm_multiframe_identification_keeps_the_reassembled_payload()
    {
        var stream = new ScriptedByteStream().InitOk();
        for (var i = 0; i < 6; i++) stream.Reply("OK");
        stream.Reply("NO DATA");
        for (var i = 0; i < 5; i++) stream.Reply("OK");
        stream.Reply("01B\r0: 62 F0 FE 00 01 02\r1: 03 04 05 06 07 08 09\r2: 0A 0B 0C 0D 0E 0F 10\r3: 11 12 13 14 01 23 45\r");
        var log = new TrafficLog();
        var result = await EcuIdentificationCapture.RunAsync(new Elm327Channel(stream, TimeSpan.Zero), log, CancellationToken.None);
        Assert.Equal(EcuCaptureOutcome.UnresolvedEcu, result.Outcome);
        var response = Assert.Single(log.Entries, e => e.Direction == TrafficDirection.Response);
        Assert.Equal("62F0FE000102030405060708090A0B0C0D0E0F1011121314012345", Convert.ToHexString(response.Data));
    }

    [Fact]
    public async Task Missing_adapter_initialization_never_reaches_a_diagnostic_read()
    {
        var stream = new ScriptedByteStream();
        var log = new TrafficLog();
        var result = await EcuIdentificationCapture.RunAsync(new Elm327Channel(stream, TimeSpan.Zero), log, CancellationToken.None);
        Assert.Equal(EcuCaptureOutcome.AdapterError, result.Outcome);
        Assert.Equal(new[] { "ATZ\r" }, stream.Writes);
        Assert.Equal(TrafficDirection.Error, Assert.Single(log.Entries).Direction);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Disconnect_stops_after_first_attempt_and_preserves_partial_trace()
    {
        var adapter = new ThrowingChannel(new SimulatorChannel(new TrafficLog()))
            .ThrowOnCall(1, new AdapterDisconnectedException("unplugged"));
        var log = new TrafficLog();
        var result = await EcuIdentificationCapture.RunAsync(adapter, log, CancellationToken.None);
        Assert.Equal(EcuCaptureOutcome.AdapterError, result.Outcome);
        Assert.Contains("unplugged", result.Detail);
        Assert.Single(adapter.Sent);
        Assert.Single(log.Entries, e => e.Direction == TrafficDirection.Request);
        Assert.Contains(log.Entries, e => e.Direction == TrafficDirection.Error);
    }

    [Fact]
    public async Task Cancellation_before_open_never_touches_the_adapter()
    {
        var stream = new ScriptedByteStream();
        var result = await EcuIdentificationCapture.RunAsync(new Elm327Channel(stream, TimeSpan.Zero), new TrafficLog(),
            new CancellationToken(canceled: true));
        Assert.Equal(EcuCaptureOutcome.Cancelled, result.Outcome);
        Assert.False(stream.Opened);
        Assert.Empty(stream.Writes);
        Assert.True(stream.Disposed);
    }
}
