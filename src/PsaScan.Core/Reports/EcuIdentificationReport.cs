using System.Text.Json;
using PsaScan.Core.Logging;
using PsaScan.Core.Vehicle;

namespace PsaScan.Core.Reports;

/// <summary>Extracts identification evidence from an existing diagnostic log without opening a channel.</summary>
public static class EcuIdentificationReport
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Write(TrafficLog log)
    {
        var responses = ReadResponses(log);

        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            identifier = "UDS F0FE",
            ecuModel = (string?)null,
            status = responses.Length == 0 ? "no-identification-response" : "unresolved-ecu",
            responses
        }, Options);
    }

    public static string WriteCapture(TrafficLog log, string profileId, bool simulated, string adapterSettings,
        EcuCaptureResult result) => JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            selectedProfile = profileId,
            source = simulated ? "simulator" : "serial",
            adapterSettings,
            rawLog = "traffic.json",
            identifier = "UDS F0FE",
            ecuModel = (string?)null,
            status = result.Outcome switch
            {
                EcuCaptureOutcome.UnresolvedEcu => "unresolved-ecu",
                EcuCaptureOutcome.NegativeResponse => "negative-response",
                EcuCaptureOutcome.NoResponse => "no-identification-response",
                EcuCaptureOutcome.UnexpectedResponse => "unexpected-response",
                EcuCaptureOutcome.AdapterError => "adapter-error",
                EcuCaptureOutcome.Cancelled => "cancelled",
                _ => throw new ArgumentOutOfRangeException(nameof(result))
            },
            vinRead = result.VinRead,
            detail = result.Detail,
            responses = ReadResponses(log)
        }, Options);

    private sealed record Observation(DateTimeOffset Time, string ResponseCanId, string RawResponse,
        string? CandidateCalibrationReference);

    private static Observation[] ReadResponses(TrafficLog log) => log.Entries
        .Where(e => e.Direction == TrafficDirection.Response && e.Data is not null
                    && e.Data.AsSpan().StartsWith(EcuIdentificationCapture.PositiveResponsePrefix))
        .Select(e => new Observation(e.Time, e.CanId.ToString("X3"),
            BitConverter.ToString(e.Data).Replace('-', ' '), ReadCandidateReference(e)))
        .ToArray();

    private static string? ReadCandidateReference(TrafficEntry entry)
    {
        // PSA-RE describes this layout for A9 and K0 engine candidates on response ID 688.
        // Its 24-byte data field uses 1-based positions, after the three UDS header bytes.
        const int payloadLength = 24;
        const int referenceOffset = 21;
        var headerLength = EcuIdentificationCapture.PositiveResponsePrefix.Length;
        if (entry.CanId != EcuIdentificationCapture.EngineResponseId || entry.Data.Length != headerLength + payloadLength)
            return null;

        var reference = Convert.ToHexString(entry.Data.AsSpan(headerLength + referenceOffset, 3));
        return reference.All(char.IsAsciiDigit) ? reference : null;
    }
}
