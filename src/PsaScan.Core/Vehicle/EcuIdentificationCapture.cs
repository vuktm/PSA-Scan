using PsaScan.Core.Logging;
using PsaScan.Core.Transport;

namespace PsaScan.Core.Vehicle;

public enum EcuCaptureOutcome { UnresolvedEcu, NegativeResponse, NoResponse, UnexpectedResponse, AdapterError, Cancelled }

public record EcuCaptureResult(EcuCaptureOutcome Outcome, bool VinRead, string? Detail = null);

/// <summary>One read of the emissions ECU VIN and one read of the documented PSA engine identification record.</summary>
public static class EcuIdentificationCapture
{
    private static readonly byte[] EngineRequest = { 0x22, 0xF0, 0xFE };
    internal static ReadOnlySpan<byte> PositiveResponsePrefix => [0x62, 0xF0, 0xFE];
    internal const ushort EngineRequestId = 0x6A8;
    internal const ushort EngineResponseId = 0x688;

    // PSA-RE records this route and DID for both A9 and K0 engine candidates. It is
    // provisional for each test vehicle. No session change or alternate route is attempted.
    public static async Task<EcuCaptureResult> RunAsync(IDiagnosticChannel adapter, TrafficLog log, CancellationToken ct)
    {
        var vinRead = false;
        var initialized = false;
        var step = "Adapter initialization";
        try
        {
            await using var channel = new ReadOnlyChannel(new LoggingChannel(adapter, log));
            await channel.OpenAsync(ct).ConfigureAwait(false);
            initialized = true;
            log.Add(new TrafficEntry(DateTimeOffset.UtcNow, TrafficDirection.Info, 0, Array.Empty<byte>(), channel.Description));

            step = "VIN";
            vinRead = await VinReader.ReadAsync(channel, ct).ConfigureAwait(false) is not null;
            step = "Engine identification";
            var reply = await channel.SendAsync(EngineRequestId, EngineResponseId, (byte[])EngineRequest.Clone(),
                TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            if (reply.Length > PositiveResponsePrefix.Length && reply.AsSpan().StartsWith(PositiveResponsePrefix))
                return new(EcuCaptureOutcome.UnresolvedEcu, vinRead);
            if (reply is [0x7F, 0x22, var code])
                return new(EcuCaptureOutcome.NegativeResponse, vinRead, $"UDS negative response 0x{code:X2}");
            return new(EcuCaptureOutcome.UnexpectedResponse, vinRead, "Unexpected identification response");
        }
        catch (NoResponseException ex) when (initialized)
        {
            return new(EcuCaptureOutcome.NoResponse, vinRead, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(EcuCaptureOutcome.Cancelled, vinRead, $"{step} cancelled");
        }
        catch (Exception ex) when (ex is AdapterException or AdapterDisconnectedException or IOException or TimeoutException or NoResponseException)
        {
            var detail = $"{step}: {ex.Message}";
            log.Add(new TrafficEntry(DateTimeOffset.UtcNow, TrafficDirection.Error, 0, Array.Empty<byte>(), detail));
            return new(EcuCaptureOutcome.AdapterError, vinRead, detail);
        }
    }

    internal sealed class ReadOnlyChannel(IDiagnosticChannel inner) : IDiagnosticChannel
    {
        private static readonly byte[] VinRequest = { 0x09, 0x02 };
        public string Description => inner.Description;
        public bool IsOpen => inner.IsOpen;
        public Task OpenAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return inner.OpenAsync(ct);
        }

        public Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request,
            TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var payload = (byte[])request.Clone();
            var allowed = (requestId, responseId) switch
            {
                (0x7E0, 0x7E8) => payload.AsSpan().SequenceEqual(VinRequest),
                (EngineRequestId, EngineResponseId) => payload.AsSpan().SequenceEqual(EngineRequest),
                _ => false
            };
            if (!allowed)
                throw new InvalidOperationException("Request is outside the read-only ECU identification plan.");
            return inner.SendAsync(requestId, responseId, payload, timeout, ct);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
