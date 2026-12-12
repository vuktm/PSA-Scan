using PsaScan.Core.LiveData;

namespace PsaScan.Core.Transport.Simulator;

/// <summary>
/// Demo mode for live data: answers OBD <c>01 xx</c>, KWP <c>21 xx</c> and UDS <c>22 hh ll</c> requests with
/// smoothly moving values (a pure function of elapsed time), and passes everything else to the inner channel.
/// Only the EDC17C10_BR2 engine and BSI2010 records are simulated.
/// </summary>
public sealed class LiveSimulatorChannel : IDiagnosticChannel
{
    private const ushort ObdRequestId = 0x7E0;
    private const string EngineModule = "engine", EngineModel = "EDC17C10_BR2";
    private const string BsiModule = "bsi", BsiModel = "BSI2010";

    private readonly IDiagnosticChannel _inner;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _start;
    private readonly Dictionary<byte, ReadingDefinition> _obd = new();
    private readonly Dictionary<(ReadingService, ushort), List<ReadingDefinition>> _records = new();
    private readonly Dictionary<(ReadingService, ushort), List<IdentificationRecord>> _identification = new();

    public LiveSimulatorChannel(IDiagnosticChannel inner, ReadingCatalog catalog, TimeProvider? clock = null)
    {
        _inner = inner;
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetUtcNow();

        foreach (var r in catalog.Standard)
            if (r.Service == ReadingService.Obd01) _obd[(byte)r.Identifier] = r;

        foreach (var r in catalog.For(EngineModule, EngineModel).Where(r => r.EcuModel == EngineModel)
                     .Concat(catalog.For(BsiModule, BsiModel).Where(r => r.EcuModel == BsiModel)))
        {
            if (r.Service == ReadingService.Obd01) continue;
            var key = (r.Service, r.Identifier);
            if (!_records.TryGetValue(key, out var list)) _records[key] = list = new();
            list.Add(r);
        }

        foreach (var i in catalog.Identification(EngineModule).Where(i => i.EcuModel == EngineModel)
                     .Concat(catalog.Identification(BsiModule).Where(i => i.EcuModel == BsiModel)))
        {
            var key = (i.Service, i.Identifier);
            if (!_identification.TryGetValue(key, out var list)) _identification[key] = list = new();
            list.Add(i);
        }
    }

    public string Description => _inner.Description;
    public bool IsOpen => _inner.IsOpen;
    public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsOpen) throw new InvalidOperationException("The simulator channel is not open.");
        ct.ThrowIfCancellationRequested();
        var t = (_clock.GetUtcNow() - _start).TotalSeconds;

        if (request.Length >= 1)
        {
            if (requestId == ObdRequestId && request[0] == 0x01 && request.Length == 2)
                return AnswerObd(request[1], t);
            if (request[0] == 0x21 && request.Length == 2 && TryRecord(ReadingService.Kwp21, request[1], t, out var kwp))
                return new byte[] { 0x61, request[1] }.Concat(kwp).ToArray();
            if (request[0] == 0x22 && request.Length == 3)
            {
                var did = (ushort)((request[1] << 8) | request[2]);
                if (TryRecord(ReadingService.Uds22, did, t, out var uds))
                    return new byte[] { 0x62, request[1], request[2] }.Concat(uds).ToArray();
            }
            if (requestId != ObdRequestId && IsSessionOrTesterPresent(request))
            {
                // Keep whatever the recording already answers (fault demo), otherwise answer positively.
                try { return await _inner.SendAsync(requestId, responseId, request, timeout, ct); }
                catch (NoResponseException) { return AnswerSession(request); }
            }
        }
        return await _inner.SendAsync(requestId, responseId, request, timeout, ct);
    }

    private static bool IsSessionOrTesterPresent(byte[] r) =>
        (r[0] == 0x10 && r.Length == 2 && r[1] is 0xC0 or 0x03) || (r[0] == 0x3E && r.Length is 1 or 2);

    private static byte[] AnswerSession(byte[] r) => r[0] switch
    {
        0x10 when r[1] == 0x03 => new byte[] { 0x50, 0x03, 0x00, 0x32, 0x01, 0xF4 },
        0x10 => new byte[] { 0x50, 0xC0 },
        _ => r.Length == 2 ? new byte[] { 0x7E, r[1] } : new byte[] { 0x7E },
    };

    private byte[] AnswerObd(byte pid, double t)
    {
        if (pid % 0x20 == 0)
        {
            var bitmap = new byte[4];
            for (var k = 1; k <= 32; k++)
            {
                var supported = k == 32
                    ? _obd.Keys.Any(p => p > pid + 0x20)
                    : _obd.ContainsKey((byte)(pid + k));
                if (supported) bitmap[(k - 1) / 8] |= (byte)(0x80 >> ((k - 1) % 8));
            }
            return new byte[] { 0x41, pid }.Concat(bitmap).ToArray();
        }
        if (!_obd.TryGetValue(pid, out var def))
            throw new NoResponseException($"Simulator: PID {pid:X2} not supported (NO DATA)");
        var data = new byte[def.RecordLength];
        Write(def, data, t);
        return new byte[] { 0x41, pid }.Concat(data).ToArray();
    }

    private bool TryRecord(ReadingService service, ushort id, double t, out byte[] data)
    {
        data = Array.Empty<byte>();
        var key = (service, id);
        var hasReadings = _records.TryGetValue(key, out var readings);
        var hasIdent = _identification.TryGetValue(key, out var idents);
        if (!hasReadings && !hasIdent) return false;

        var length = Math.Max(
            readings?.Max(r => r.RecordLength) ?? 0,
            0);
        var identLength = idents is null ? 0 : idents.Max(i => ExtentBytes(i.Params));
        if (readings is not null && readings.Any(r => r.RecordLength < 0))
            length = Math.Max(length, readings.Max(r => ExtentBytes(r.Params)));
        data = new byte[Math.Max(length, identLength)];

        if (readings is not null)
        {
            foreach (var r in readings.Where(r => !IsMoving(r))) Write(r, data, t);
            foreach (var r in readings.Where(IsMoving)) Write(r, data, t);
        }
        if (idents is not null)
            foreach (var i in idents)
                foreach (var p in i.Params)
                    WriteParam(p, data, p.Name == "NAME_SUPPLIER" ? 3 : 0);
        return true;
    }

    private static int ExtentBytes(IReadOnlyList<ReadingParam> ps)
    {
        var max = 0;
        foreach (var p in ps)
        {
            var (start, len) = ReadingDecoder.ParseBits(p.Bits, 0);
            max = Math.Max(max, (start + len + 7) / 8);
        }
        return max;
    }

    // ---- values -------------------------------------------------------------------------------------------

    private static bool IsMoving(ReadingDefinition r) => MovingValue(r, 0) is not null;

    /// <summary>The engineering value for readings that move, or null for static ones.</summary>
    private static double? MovingValue(ReadingDefinition r, double t)
    {
        if (r.Params.Count == 0) return null;
        var name = r.Params[0].Name;
        if (r.Id == "obd.010C" || name == "ENGINE_SPEED") return Rpm(t);
        if (r.Id == "obd.0123") return RailBar(t) * 100.0;          // kPa
        if (r.Id == "obd.0105" || name is "ENGINE_COOLANT_TEMPERATURE" or "COOLANT_TEMPERATURE") return Coolant(t);
        if (name == "TOTAL_WEIGHT_SOOT_PARTICLE_FILTER") return Soot(t);
        return null;
    }

    private static double Rpm(double t) => 1890 - 1110 * Math.Cos(2 * Math.PI * t / 20);          // 780..3000
    private static double RailBar(double t) => 725 - 475 * Math.Cos(2 * Math.PI * t / 20);        // 250..1200
    private static double Coolant(double t) => 20 + 70 * (1 - Math.Exp(-t / 120));               // warms up to 90
    private static double Soot(double t) => 10 + 0.01 * t;                                        // slowly rising

    private static void Write(ReadingDefinition r, byte[] data, double t)
    {
        if (r.Params.Count == 0) return;
        var p = r.Params[0];
        var value = MovingValue(r, t);
        if (value is not null) { WriteParam(p, data, Encode(p, value.Value)); return; }
        WriteParam(p, data, StaticRaw(p));
    }

    /// <summary>A quarter of the range for wider unsigned numbers, zero otherwise (always decodes Ok).</summary>
    private static long StaticRaw(ReadingParam p)
    {
        if (p.Type != ParamType.Uint) return 0;
        var (_, len) = ReadingDecoder.ParseBits(p.Bits, 0);
        return len is >= 4 and <= 32 ? (1L << len) / 4 : 0;
    }

    /// <summary>Inverse of the decoder's raw × factor + offset for unsigned params.</summary>
    private static long Encode(ReadingParam p, double value) => (long)Math.Round((value - p.Offset) / p.Factor);

    private static void WriteParam(ReadingParam p, byte[] data, long raw)
    {
        int start, len;
        try { (start, len) = ReadingDecoder.ParseBits(p.Bits, data.Length); }
        catch (FormatException) { return; }
        if (len is <= 0 or > 62 || start + len > data.Length * 8) return;
        var max = (1L << len) - 1;
        var v = (ulong)Math.Clamp(raw, 0, max);
        for (var i = 0; i < len; i++)
        {
            var bit = start + i;
            var on = ((v >> (len - 1 - i)) & 1) == 1;
            var mask = (byte)(0x80 >> (bit % 8));
            if (on) data[bit / 8] |= mask; else data[bit / 8] &= (byte)~mask;
        }
    }
}
