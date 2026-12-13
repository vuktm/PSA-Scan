namespace PsaScan.Core.LiveData;

/// <summary>
/// The standard OBD <c>01 01</c> request used by auto-record on fault: engine light (MIL, byte A bit 7) and the
/// number of stored engine codes (byte A bits 0–6). Internal to auto-record: not a table row and never recorded.
/// </summary>
public static class EngineFaultStatus
{
    public const byte Pid = 0x01;
    /// <summary>The reading id its samples carry, so they can be told apart from the table's readings.</summary>
    public const string ReadingId = "auto.0101";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private static readonly ReadingDefinition Definition = new(
        ReadingId, "engine", null, "Engine light and stored codes", "Auto-record", ReadingService.Obd01, Pid, -1, // only byte A is used: any length will do
        new[] { new ReadingParam("DTC_COUNT", "Stored engine codes", "1.6-1.0", ParamType.Uint, 1, 0, null, new Dictionary<long, string>()) },
        "obd", true, null);

    /// <summary>The <c>01 01</c> request to the engine (0x7E0/0x7E8), sent at most every 3 s.</summary>
    public static LiveRequest Request(string engineModuleId) =>
        new(engineModuleId, 0x7E0, 0x7E8, ReadingService.Obd01, new byte[] { 0x01, Pid }, new[] { Definition with { ModuleId = engineModuleId } })
        {
            MinInterval = Interval,
        };

    /// <summary>Reads MIL and the stored-code count from the record (the bytes after <c>41 01</c>).</summary>
    public static bool TryParse(byte[]? raw, out bool mil, out int count)
    {
        mil = false;
        count = 0;
        if (raw is not { Length: >= 1 }) return false;
        mil = (raw[0] & 0x80) != 0;
        count = raw[0] & 0x7F;
        return true;
    }
}
