using PsaScan.Core.Database;
using PsaScan.Core.Transport;

namespace PsaScan.Core.LiveData;

/// <summary>A fault snapshot read from the ECU: the fault code and the values of <c>SnapshotRecord.Params[1..]</c>, in order.</summary>
public record FaultSnapshot(ushort Dtc, IReadOnlyList<DecodedValue> Values);

/// <summary>
/// Reads the snapshot (freeze frame) an ECU stored with a fault. Read-only, and UNVERIFIED: PSA-RE documents
/// KWP <c>21 LID [OPTION...]</c>, so it opens the KWP session (<c>10 C0</c>), asks <c>21 87 hi lo</c> for the
/// fault, and if that is refused or unanswered asks plain <c>21 87</c>, which is accepted only when the record's
/// fault code matches. Every payload is checked with <see cref="LiveRequestPlan.IsAllowed"/>.
/// </summary>
public static class FaultSnapshotReader
{
    /// <returns>The snapshot, or null when none could be read for this fault (no answer, refused, other code).
    /// Adapter disconnects and cancellation propagate.</returns>
    public static async Task<FaultSnapshot?> ReadAsync(
        IDiagnosticChannel ch, ModuleDefinition m, SnapshotRecord rec, ushort dtc, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var s = await Send(ch, m, new byte[] { 0x10, 0xC0 }, timeout, ct);
            if (s.Length < 1 || s[0] != 0x50) return null;

            byte[]? answer;
            try
            {
                answer = await Send(ch, m, new byte[] { 0x21, rec.Lid, (byte)(dtc >> 8), (byte)dtc }, timeout, ct);
                if (!IsPositive(answer, rec)) answer = null;
            }
            catch (NoResponseException)
            {
                answer = null;
            }
            answer ??= await Send(ch, m, new byte[] { 0x21, rec.Lid }, timeout, ct);
            if (!IsPositive(answer, rec)) return null;

            var data = answer[2..];
            if (ReadingDecoder.SnapshotCode(rec, data) != dtc) return null;
            return new FaultSnapshot(dtc, ReadingDecoder.DecodeSnapshot(rec, data));
        }
        catch (Exception ex) when (ex is NoResponseException or AdapterException)
        {
            return null;
        }
    }

    private static bool IsPositive(byte[] r, SnapshotRecord rec) => r.Length > 2 && r[0] == 0x61 && r[1] == rec.Lid;

    private static Task<byte[]> Send(IDiagnosticChannel ch, ModuleDefinition m, byte[] payload, TimeSpan timeout, CancellationToken ct)
    {
        if (!LiveRequestPlan.IsAllowed(payload))
            throw new InvalidOperationException("Request not allowed for fault snapshots.");
        return ch.SendAsync(m.RequestId, m.ResponseId, payload, timeout, ct);
    }
}
