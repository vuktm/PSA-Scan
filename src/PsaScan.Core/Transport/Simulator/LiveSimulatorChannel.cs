using PsaScan.Core.LiveData;
using PsaScan.Core.Protocols;

namespace PsaScan.Core.Transport.Simulator;

/// <summary>
/// Demo mode for live data: answers OBD <c>01 xx</c>, KWP <c>21 xx</c> and UDS <c>22 hh ll</c> requests with
/// smoothly moving values (a pure function of elapsed time), and passes everything else to the inner channel.
/// Only the EDC17C10_BR2 engine and BSI2010 records are simulated. Every Basics / DPF / Injectors preset reading
/// moves or drifts within a plausible range; <c>latency</c> makes each live-data answer take as long as a real
/// adapter's (the app uses 50 ms, 20-40 readings/s; tests default to none).
/// <para>Fault snapshots (EDC17C10_BR2 LID 0x87): <c>21 87 hh ll</c> is answered for any code, echoing it, with
/// fixed plausible values. Plain <c>21 87</c> is answered with the module's most recent demo fault: the
/// simulator asks the inner channel (the demo recording) for the module's fault list (<c>19 02 09</c>, then
/// <c>17 FF 00</c>) and uses the last code; with no fault there it gives no answer.</para>
/// <para><c>01 01</c> (engine light and stored-code count, for auto-record on fault) is answered from
/// <see cref="EngineLight"/> and <see cref="StoredEngineCodes"/>: light off, no codes, unless a test scripts them.</para>
/// </summary>
public sealed class LiveSimulatorChannel : IDiagnosticChannel
{
    private const ushort ObdRequestId = 0x7E0;
    private const string EngineModule = "engine", EngineModel = "EDC17C10_BR2";
    private const string BsiModule = "bsi", BsiModel = "BSI2010";
    private const byte SnapshotLid = 0x87;

    private readonly IDiagnosticChannel _inner;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _start;
    private readonly TimeSpan _latency;
    private readonly Dictionary<byte, ReadingDefinition> _obd = new();
    private readonly Dictionary<(ReadingService, ushort), List<ReadingDefinition>> _records = new();
    private readonly Dictionary<(ReadingService, ushort), List<IdentificationRecord>> _identification = new();
    private readonly SnapshotRecord? _snapshot;

    public LiveSimulatorChannel(IDiagnosticChannel inner, ReadingCatalog catalog, TimeProvider? clock = null, TimeSpan? latency = null)
    {
        _inner = inner;
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetUtcNow();
        _latency = latency ?? TimeSpan.Zero;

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

        _snapshot = catalog.Snapshots(EngineModule, EngineModel).FirstOrDefault(s => s.Lid == SnapshotLid);

        foreach (var i in catalog.Identification(EngineModule).Where(i => i.EcuModel == EngineModel)
                     .Concat(catalog.Identification(BsiModule).Where(i => i.EcuModel == BsiModel)))
        {
            var key = (i.Service, i.Identifier);
            if (!_identification.TryGetValue(key, out var list)) _identification[key] = list = new();
            list.Add(i);
        }
    }

    private volatile bool _engineLight;
    private volatile int _storedEngineCodes;

    /// <summary>
    /// Engine light (MIL) reported by <c>01 01</c> (auto-record on fault). Off by default, also in demo mode; tests
    /// set it to script a fault. Thread-safe.
    /// </summary>
    public bool EngineLight { get => _engineLight; set => _engineLight = value; }

    /// <summary>Number of stored engine codes reported by <c>01 01</c> (0–127; more is clamped). 0 by default.</summary>
    public int StoredEngineCodes { get => _storedEngineCodes; set => _storedEngineCodes = Math.Clamp(value, 0, 0x7F); }

    public string Description => _inner.Description;
    public bool IsOpen => _inner.IsOpen;
    public Task OpenAsync(CancellationToken ct) => _inner.OpenAsync(ct);
    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public async Task<byte[]> SendAsync(ushort requestId, ushort responseId, byte[] request, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsOpen) throw new InvalidOperationException("The simulator channel is not open.");
        ct.ThrowIfCancellationRequested();
        var t = (_clock.GetUtcNow() - _start).TotalSeconds;

        if (request.Length >= 1 && _latency > TimeSpan.Zero && IsLiveRequest(request))
            await Task.Delay(_latency, _clock, ct);

        if (request.Length >= 1)
        {
            if (requestId == ObdRequestId && request[0] == 0x01 && request.Length == 2)
                return AnswerObd(request[1], t);
            if (_snapshot is not null && request[0] == 0x21 && request.Length is 2 or 4 && request[1] == SnapshotLid
                && requestId != ObdRequestId)
            {
                var code = request.Length == 4
                    ? (ushort)((request[2] << 8) | request[3])
                    : await LatestDemoFaultAsync(requestId, responseId, timeout, ct)
                      ?? throw new NoResponseException("Simulator: no fault snapshot stored (NO DATA)");
                return new byte[] { 0x61, SnapshotLid }.Concat(SnapshotData(_snapshot, code)).ToArray();
            }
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

    /// <summary>The last fault code in the module's demo fault list (UDS or KWP), or null when there is none.</summary>
    private async Task<ushort?> LatestDemoFaultAsync(ushort requestId, ushort responseId, TimeSpan timeout, CancellationToken ct)
    {
        foreach (var (ask, decode) in new (byte[], Func<byte[], IReadOnlyList<Dtc>>)[]
                 {
                     (new byte[] { 0x19, 0x02, 0x09 }, DtcDecoder.DecodeUds),
                     (new byte[] { 0x17, 0xFF, 0x00 }, DtcDecoder.DecodeKwp),
                 })
        {
            try
            {
                var dtcs = decode(await _inner.SendAsync(requestId, responseId, ask, timeout, ct));
                if (dtcs.Count > 0) return Convert.ToUInt16(dtcs[^1].RawHex.Replace(" ", "")[..4], 16);
            }
            catch (Exception ex) when (ex is NoResponseException or UnexpectedResponseException) { }
        }
        return null;
    }

    /// <summary>A snapshot record for <paramref name="code"/>: warm engine at a steady 70 km/h cruise.</summary>
    private static byte[] SnapshotData(SnapshotRecord rec, ushort code)
    {
        var data = new byte[Math.Max(rec.RecordLength, ExtentBytes(rec.Params))];
        WriteParam(rec.Selector, data, code);
        foreach (var p in rec.Params.Skip(1))
        {
            double? value = p.Name switch
            {
                "ENGINE_COOLANT_TEMPERATURE" => 88,
                "ENGINE_SPEED" => 2150,
                "PRESSURE_RAIL" => 1050,               // bar
                "TURBOCHARGING_PRESSURE" => 1650,      // mbar, absolute
                "VEHICLE_SPEED" => 72,
                "INLET_AIR_TEMPERATURE" => 31,
                "ATMOSPHERIC_PRESSURE" => 1010,        // mbar
                "BATTERY_VOLTAGE" => 14.05,
                "VEHICLE_MILEAGE_WHEN_FAULT_APPEARED" => 98765,
                _ => null,
            };
            WriteParam(p, data, value is null ? StaticRaw(p) : Encode(p, value.Value));
        }
        return data;
    }

    private static bool IsLiveRequest(byte[] r) =>
        (r[0] is 0x01 or 0x21 && r.Length == 2) || (r[0] == 0x22 && r.Length == 3);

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
                    : _obd.ContainsKey((byte)(pid + k)) || pid + k == EngineFaultStatus.Pid;
                if (supported) bitmap[(k - 1) / 8] |= (byte)(0x80 >> ((k - 1) % 8));
            }
            return new byte[] { 0x41, pid }.Concat(bitmap).ToArray();
        }
        if (pid == EngineFaultStatus.Pid)
            return new byte[] { 0x41, pid, (byte)((EngineLight ? 0x80 : 0) | StoredEngineCodes), 0x00, 0x00, 0x00 };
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

    /// <summary>The engineering value for readings that move or drift, or null for static ones.</summary>
    private static double? MovingValue(ReadingDefinition r, double t)
    {
        if (r.Params.Count == 0) return null;
        var name = r.Params[0].Name;
        switch (r.Id)
        {
            case "obd.010C": return Rpm(t);
            case "obd.0123": return RailBar(t) * 100.0;                       // kPa
            case "obd.0105": return Coolant(t);
            case "obd.0104": return 20 + 50 * Drive(t);                       // engine load, %
            case "obd.010B": return 100 + 120 * Drive(t);                     // intake pressure, kPa (boost)
            case "obd.0110": return 8 + 40 * Drive(t);                        // air flow, g/s
            case "obd.0142": return 14.1 + 0.15 * Math.Sin(2 * Math.PI * t / 7); // battery, V
        }
        return name switch
        {
            "ENGINE_SPEED" => Rpm(t),
            "ENGINE_COOLANT_TEMPERATURE" or "COOLANT_TEMPERATURE" => Coolant(t),
            "TOTAL_WEIGHT_SOOT_PARTICLE_FILTER" => Soot(t),
            "DIFFERENCE_PRESSURE_BETWEEN_PARTICULATE_EMISSION" => 5 + 35 * Drive(t),      // mbar, follows the revs
            "DISTANCE_TRAVELLED_SINCE_LAST_REGENERATION" => (180 + 0.03 * t) % 400,      // km, ~100 km/h
            "STATUS_REGENERATION" => t % 300 >= 270 ? 1 : 0,                             // 30 s active every 5 min
            "LOW_ADDITIVE_LEVEL_REACHED" => 0,
            "QUANTITY_ADDITIVE" => 120 + 0.001 * t,                                       // g, slowly rising
            "CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_1" => Injector(t, 0.0, 0),
            "CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_2" => Injector(t, 1.5, 1),           // the one to look at
            "CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_3" => Injector(t, -0.2, 2),
            "CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_4" => Injector(t, 0.2, 3),
            _ => null,
        };
    }

    private static double Rpm(double t) => 1890 - 1110 * Math.Cos(2 * Math.PI * t / 20);          // 780..3000
    private static double Drive(double t) => (Rpm(t) - 780) / 2220;                               // 0..1 with the revs
    private static double RailBar(double t) => 725 - 475 * Math.Cos(2 * Math.PI * t / 20);        // 250..1200
    private static double Coolant(double t) => 20 + 70 * (1 - Math.Exp(-t / 120));               // warms up to 90
    private static double Soot(double t) => 10 + 0.01 * Math.Min(t, 1800);                        // slowly rising, 10..28
    private static double Injector(double t, double centre, int cylinder) =>                     // mg/stroke, ±0.3
        centre + 0.3 * Math.Sin(2 * Math.PI * t / 6 + cylinder * 1.3);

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
