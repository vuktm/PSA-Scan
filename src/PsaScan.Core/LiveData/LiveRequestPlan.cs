using PsaScan.Core.Database;

namespace PsaScan.Core.LiveData;

/// <summary>One read request shared by every selected reading with the same (module, service, identifier).</summary>
public record LiveRequest(
    string ModuleId, ushort RequestId, ushort ResponseId, ReadingService Service,
    byte[] Payload, IReadOnlyList<ReadingDefinition> Readings)
{
    /// <summary>
    /// Null: sent every cycle. Otherwise sent at most this often (by the poller's clock); in the cycles between, the
    /// request is skipped and gives no samples at all.
    /// </summary>
    public TimeSpan? MinInterval { get; init; }
}

/// <summary>Groups selected readings into requests and guards that live data only ever sends read-only services.</summary>
public static class LiveRequestPlan
{
    private const ushort ObdRequestId = 0x7E0;
    private const ushort ObdResponseId = 0x7E8;

    /// <summary>OBD requests first, then module requests in vehicle module order; within a module by service, then identifier.</summary>
    public static IReadOnlyList<LiveRequest> Build(VehicleProfile v, IEnumerable<ReadingDefinition> selected)
    {
        var modules = v.Modules.Select((m, i) => (m, i)).ToDictionary(x => x.m.Id, x => x);
        var groups = new List<(int Order, ReadingService Service, ushort Identifier, LiveRequest Request, List<ReadingDefinition> Readings)>();
        var index = new Dictionary<(string, ReadingService, ushort), int>();

        foreach (var r in selected)
        {
            if (!modules.TryGetValue(r.ModuleId, out var mod))
                throw new ArgumentException($"Reading '{r.Id}' belongs to module '{r.ModuleId}', which is not in vehicle '{v.Id}'.", nameof(selected));

            var isObd = r.Service == ReadingService.Obd01;
            var key = (r.ModuleId, r.Service, r.Identifier);
            if (index.TryGetValue(key, out var at))
            {
                groups[at].Readings.Add(r);
                continue;
            }

            var list = new List<ReadingDefinition> { r };
            var request = new LiveRequest(
                r.ModuleId,
                isObd ? ObdRequestId : mod.m.RequestId,
                isObd ? ObdResponseId : mod.m.ResponseId,
                r.Service, Payload(r), list);
            index[key] = groups.Count;
            groups.Add((isObd ? -1 : mod.i, r.Service, r.Identifier, request, list));
        }

        return groups
            .OrderBy(g => g.Order).ThenBy(g => g.Service).ThenBy(g => g.Identifier)
            .Select(g => g.Request).ToList();
    }

    private static byte[] Payload(ReadingDefinition r) => r.Service switch
    {
        ReadingService.Obd01 => new byte[] { 0x01, (byte)r.Identifier },
        ReadingService.Kwp21 => new byte[] { 0x21, (byte)r.Identifier },
        ReadingService.Uds22 => new byte[] { 0x22, (byte)(r.Identifier >> 8), (byte)r.Identifier },
        _ => throw new ArgumentException($"Reading '{r.Id}' has unsupported service {r.Service}."),
    };

    /// <summary>
    /// True only for 10 03, 10 C0, 3E 00, 3E, 22 hh ll, 21 xx, 01 xx and the fault snapshot read
    /// 21 87 hh ll (LID 0x87 with a fault code; no other LID takes options).
    /// </summary>
    public static bool IsAllowed(byte[] payload) => payload.Length switch
    {
        1 => payload[0] == 0x3E,
        2 => (payload[0] == 0x10 && payload[1] is 0x03 or 0xC0)
             || (payload[0] == 0x3E && payload[1] == 0x00)
             || payload[0] is 0x21 or 0x01,
        3 => payload[0] == 0x22,
        4 => payload[0] == 0x21 && payload[1] == 0x87,
        _ => false,
    };
}
