using PsaScan.Core.LiveData;
using PsaScan.Core.Transport;

namespace PsaScan.Presentation.LiveData;

/// <summary>Asks the engine which standard (mode 01) PIDs it supports: <c>01 00</c>, then <c>01 20/40/60</c> while the "next range" bit is set.</summary>
internal static class ObdPidSupport
{
    private const ushort RequestId = 0x7E0, ResponseId = 0x7E8;

    /// <summary>The rail pressure PIDs a preset's "obd.0123" may stand for, in order of preference.</summary>
    public static readonly byte[] RailPressurePids = { 0x23, 0x22, 0x59 };

    /// <returns>The supported PIDs, or null when the engine did not answer <c>01 00</c>. Disconnects and cancellation propagate.</returns>
    public static async Task<HashSet<byte>?> QueryAsync(IDiagnosticChannel ch, TimeSpan timeout, CancellationToken ct)
    {
        var supported = new HashSet<byte>();
        for (var range = 0x00; range <= 0x60; range += 0x20)
        {
            var payload = new byte[] { 0x01, (byte)range };
            if (!LiveRequestPlan.IsAllowed(payload)) throw new InvalidOperationException("Request not allowed for live data.");
            byte[] r;
            try
            {
                r = await ch.SendAsync(RequestId, ResponseId, payload, timeout, ct);
            }
            catch (Exception ex) when (ex is NoResponseException or AdapterException)
            {
                return range == 0 ? null : supported;
            }
            if (r.Length < 6 || r[0] != 0x41 || r[1] != range) return range == 0 ? null : supported;

            for (var k = 1; k < 32; k++)
                if ((r[2 + (k - 1) / 8] & (0x80 >> ((k - 1) % 8))) != 0) supported.Add((byte)(range + k));
            if ((r[5] & 0x01) == 0) break; // bit 32: the next range is supported
        }
        return supported;
    }
}
