using System.Text.Json;
using FluentAssertions;
using PsaScan.Core.Logging;
using PsaScan.Core.Reports;
using PsaScan.Core.Transport;
using PsaScan.Core.Transport.Simulator;
using PsaScan.Presentation;

namespace PsaScan.Presentation.Tests;

public class EcuIdentificationExportTests
{
    [Fact]
    public async Task Replayed_identification_is_exported_from_a_saved_log_without_guessing_a_model()
    {
        var now = DateTimeOffset.UnixEpoch;
        var request = new byte[] { 0x22, 0xF0, 0xFE };
        var reply = new byte[27];
        new byte[] { 0x62, 0xF0, 0xFE }.CopyTo(reply, 0);
        new byte[] { 0x01, 0x23, 0x45 }.CopyTo(reply, 24);
        var recording = new TrafficLog();
        recording.Add(new TrafficEntry(now, TrafficDirection.Request, 0x6A8, request, null));
        recording.Add(new TrafficEntry(now, TrafficDirection.Response, 0x688, reply, null));
        var captured = new TrafficLog();
        await using var channel = new LoggingChannel(new SimulatorChannel(recording), captured);
        await channel.OpenAsync(CancellationToken.None);
        await channel.SendAsync(0x6A8, 0x688, request, TimeSpan.FromSeconds(1), CancellationToken.None);

        var path = Path.GetTempFileName();
        try
        {
            captured.SaveTo(path);
            var saver = new FakeFileSaver();
            using var vm = new LogViewModel(new TrafficLog(), saver, a => a(), () => Task.FromResult<string?>(path));
            await vm.ExportIdentificationCommand.ExecuteAsync(null);

            var file = saver.Saved.Should().ContainSingle().Subject;
            using var json = JsonDocument.Parse(file.Content);
            var root = json.RootElement;
            root.GetProperty("status").GetString().Should().Be("unresolved-ecu");
            root.GetProperty("ecuModel").ValueKind.Should().Be(JsonValueKind.Null);
            var observed = root.GetProperty("responses").EnumerateArray().Should().ContainSingle().Subject;
            observed.GetProperty("responseCanId").GetString().Should().Be("688");
            observed.GetProperty("candidateCalibrationReference").GetString().Should().Be("012345");
            observed.GetProperty("rawResponse").GetString().Should().Be(BitConverter.ToString(reply).Replace('-', ' '));
            vm.Status.Should().Be("ECU identification report saved");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Incomplete_invalid_and_other_address_responses_preserve_bytes_without_decoding()
    {
        var log = new TrafficLog();
        var now = DateTimeOffset.UnixEpoch;
        log.Add(new TrafficEntry(now, TrafficDirection.Response, 0x688, new byte[] { 0x62, 0xF0, 0xFE, 0x00 }, null));
        var invalid = new byte[27];
        new byte[] { 0x62, 0xF0, 0xFE }.CopyTo(invalid, 0);
        invalid[^1] = 0xAF;
        log.Add(new TrafficEntry(now, TrafficDirection.Response, 0x688, invalid, null));
        var otherAddress = (byte[])invalid.Clone();
        otherAddress[^1] = 0x01;
        log.Add(new TrafficEntry(now, TrafficDirection.Response, 0x652, otherAddress, null));
        log.Add(new TrafficEntry(now, TrafficDirection.Response, 0x688, new byte[] { 0x7F, 0x22, 0x31 }, null));

        using var report = JsonDocument.Parse(EcuIdentificationReport.Write(log));
        var responses = report.RootElement.GetProperty("responses").EnumerateArray().ToArray();
        responses.Should().HaveCount(3);
        responses.Should().OnlyContain(r => r.GetProperty("candidateCalibrationReference").ValueKind == JsonValueKind.Null);
        responses[0].GetProperty("rawResponse").GetString().Should().Be("62 F0 FE 00");
    }

    [Fact]
    public void Empty_log_is_reported_as_no_identification_response()
    {
        using var report = JsonDocument.Parse(EcuIdentificationReport.Write(new TrafficLog()));
        report.RootElement.GetProperty("status").GetString().Should().Be("no-identification-response");
        report.RootElement.GetProperty("responses").GetArrayLength().Should().Be(0);
    }
}
