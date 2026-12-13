using System.Text.Json;
using PsaScan.Core.Logging;

namespace PsaScan.Core.Reports;

/// <summary>Extracts identification evidence from an existing diagnostic log without opening a channel.</summary>
public static class EcuIdentificationReport
{
    private static readonly byte[] SupplierIdentifier = { 0x62, 0xF0, 0xFE };
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string Write(TrafficLog log)
    {
        var responses = log.Entries
            .Where(e => e.Direction == TrafficDirection.Response && e.Data is not null
                        && e.Data.AsSpan().StartsWith(SupplierIdentifier))
            .Select(e => new
            {
                time = e.Time,
                responseCanId = e.CanId.ToString("X3"),
                rawResponse = BitConverter.ToString(e.Data).Replace('-', ' '),
                candidateCalibrationReference = ReadCandidateReference(e)
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            identifier = "UDS F0FE",
            ecuModel = (string?)null,
            status = responses.Length == 0 ? "no-identification-response" : "unresolved-ecu",
            responses
        }, Options);
    }

    private static string? ReadCandidateReference(TrafficEntry entry)
    {
        // PSA-RE describes this layout for three K0 engine candidates on response ID 688.
        // Its 24-byte data field uses 1-based positions, after the three UDS header bytes.
        const int payloadLength = 24;
        const int referenceOffset = 21;
        if (entry.CanId != 0x688 || entry.Data.Length != SupplierIdentifier.Length + payloadLength)
            return null;

        var reference = Convert.ToHexString(entry.Data.AsSpan(SupplierIdentifier.Length + referenceOffset, 3));
        return reference.All(char.IsAsciiDigit) ? reference : null;
    }
}
