using PsaScan.Core.Database;
using PsaScan.Core.Transport;

namespace PsaScan.Core.LiveData;

/// <summary>
/// Works out which ECU model a module is. Candidate models share the same identification layout, so the
/// model is picked by the supplier name the ECU reports (NAME_SUPPLIER in identification record 0x80),
/// matched against a hand-written model → supplier map (<see cref="EcuSupplierMap"/>).
/// </summary>
public static class EngineModelDetector
{
    private const ushort SupplierRecord = 0x80;
    private const string SupplierParam = "NAME_SUPPLIER";

    /// <param name="supplierByModel">Model → supplier name for this module (see <see cref="EcuSupplierMap.Load"/>).</param>
    /// <returns>The model, or null when it cannot be told. Adapter disconnects and cancellation propagate.</returns>
    public static async Task<string?> DetectAsync(
        IDiagnosticChannel ch, ModuleDefinition m, ReadingCatalog cat,
        IReadOnlyDictionary<string, string> supplierByModel, TimeSpan timeout, CancellationToken ct)
    {
        var candidates = cat.ModelsFor(m.Id);
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];

        var record = cat.Identification(m.Id)
            .FirstOrDefault(r => r.Identifier == SupplierRecord && candidates.Contains(r.EcuModel)
                                 && r.Params.Any(p => p.Name == SupplierParam));
        var param = record?.Params.First(p => p.Name == SupplierParam);
        if (record is null || param is null || record.Service == ReadingService.Obd01) return null;

        try
        {
            byte[] request;
            byte[] expect;
            byte[] session;
            if (record.Service == ReadingService.Kwp21)
            {
                session = new byte[] { 0x10, 0xC0 };
                request = new byte[] { 0x21, (byte)record.Identifier };
                expect = new byte[] { 0x61, (byte)record.Identifier };
            }
            else
            {
                session = new byte[] { 0x10, 0x03 };
                request = new byte[] { 0x22, (byte)(record.Identifier >> 8), (byte)record.Identifier };
                expect = new byte[] { 0x62, (byte)(record.Identifier >> 8), (byte)record.Identifier };
            }

            var s = await Send(ch, m, session, timeout, ct);
            if (s.Length < 1 || s[0] != 0x50) return null;

            var r = await Send(ch, m, request, timeout, ct);
            if (r.Length <= expect.Length || !r.AsSpan(0, expect.Length).SequenceEqual(expect)) return null;

            var def = new ReadingDefinition(
                "detect.supplier", m.Id, null, SupplierParam, "Identification", record.Service,
                record.Identifier, -1, new[] { param }, "identification", false, null);
            var value = ReadingDecoder.Decode(def, r.AsSpan(expect.Length));
            if (value.Status != ValueStatus.Ok || value.Text is null) return null;

            var matches = candidates
                .Where(c => supplierByModel.TryGetValue(c, out var sup)
                            && string.Equals(sup, value.Text, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }
        catch (Exception ex) when (ex is NoResponseException or AdapterException)
        {
            return null;
        }
    }

    private static Task<byte[]> Send(IDiagnosticChannel ch, ModuleDefinition m, byte[] payload, TimeSpan timeout, CancellationToken ct)
    {
        if (!LiveRequestPlan.IsAllowed(payload))
            throw new InvalidOperationException("Request not allowed for live data.");
        return ch.SendAsync(m.RequestId, m.ResponseId, payload, timeout, ct);
    }
}
