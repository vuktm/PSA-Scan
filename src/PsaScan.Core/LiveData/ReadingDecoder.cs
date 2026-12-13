using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PsaScan.Core.LiveData;

public enum ValueStatus { Ok, DecodeError, WrongModel, NoAnswer }

public record DecodedValue(string ReadingId, ValueStatus Status, double? Number, string? Text, string? Units);

/// <summary>
/// Decodes a record (the bytes after the identifier) using PSA-RE bit notation.
/// A <see cref="ReadingDefinition"/> normally carries exactly one param; if it ever has several,
/// only the first (<c>Params[0]</c>) is decoded.
/// </summary>
public static class ReadingDecoder
{
    private static readonly Regex BitsPattern = new(@"^(\d+)\.([0-7])(?:-(\d+|n)\.([0-7]))?$", RegexOptions.Compiled);

    public static DecodedValue Decode(ReadingDefinition r, ReadOnlySpan<byte> data)
    {
        if (r.RecordLength >= 0 && data.Length != r.RecordLength)
            return Fail(r, ValueStatus.WrongModel);
        if (r.Params.Count == 0)
            return Fail(r, ValueStatus.DecodeError);
        var p = r.Params[0];
        try
        {
            var (start, len) = ParseBits(p.Bits, data.Length);
            if (start < 0 || len <= 0 || start + len > data.Length * 8)
                return Fail(r, ValueStatus.DecodeError);
            return DecodeParam(r, p, data, start, len);
        }
        catch (FormatException) { return Fail(r, ValueStatus.DecodeError); }
    }

    /// <summary>
    /// Decodes a fault snapshot record's values (every param but the selector), each with the record's length
    /// check, so a record of the wrong length gives <see cref="ValueStatus.WrongModel"/> values.
    /// Reading ids are <c>&lt;module&gt;.&lt;model&gt;.lid87.&lt;param&gt;</c>.
    /// </summary>
    public static IReadOnlyList<DecodedValue> DecodeSnapshot(SnapshotRecord rec, ReadOnlySpan<byte> data)
    {
        var values = new List<DecodedValue>();
        foreach (var p in rec.Params.Skip(1))
            values.Add(Decode(SnapshotParam(rec, p, rec.RecordLength), data));
        return values;
    }

    /// <summary>The fault code a snapshot record carries (its selector), or null when it cannot be read.</summary>
    public static long? SnapshotCode(SnapshotRecord rec, ReadOnlySpan<byte> data)
    {
        var v = Decode(SnapshotParam(rec, rec.Selector, -1), data);
        return v.Status == ValueStatus.Ok && v.Number is { } n ? (long)n : null;
    }

    private static ReadingDefinition SnapshotParam(SnapshotRecord rec, ReadingParam p, int length) =>
        new($"{rec.ModuleId}.{rec.EcuModel}.lid{rec.Lid:X2}.{p.Name}", rec.ModuleId, rec.EcuModel, p.DisplayName,
            "Snapshot", ReadingService.Kwp21, rec.Lid, length, new[] { p }, "PSA-RE", false, null);

    /// <summary>
    /// Parses PSA-RE bits notation into an absolute bit index (MSB-first from the start of data) and a length.
    /// <c>n</c> as the end byte means "to the end of data". Throws <see cref="FormatException"/> when malformed.
    /// The result may extend beyond <paramref name="dataLength"/>; callers check the range.
    /// </summary>
    public static (int StartBit, int Length) ParseBits(string bits, int dataLength)
    {
        var m = BitsPattern.Match(bits ?? "");
        if (!m.Success) throw new FormatException($"Bad bits notation '{bits}'.");
        var startByte = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        if (startByte < 1) throw new FormatException($"Bad bits notation '{bits}'.");
        var start = (startByte - 1) * 8 + (7 - int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        if (!m.Groups[3].Success) return (start, 1);
        int end;
        if (m.Groups[3].Value == "n") end = dataLength * 8 - 1;
        else
        {
            var endByte = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            if (endByte < 1) throw new FormatException($"Bad bits notation '{bits}'.");
            end = (endByte - 1) * 8 + (7 - int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
        }
        if (end < start) throw new FormatException($"Bad bits notation '{bits}'.");
        return (start, end - start + 1);
    }

    private static DecodedValue DecodeParam(ReadingDefinition r, ReadingParam p, ReadOnlySpan<byte> data, int start, int len)
    {
        switch (p.Type)
        {
            case ParamType.Bytes:
            {
                var bytes = ExtractBytes(data, start, len);
                return new(r.Id, ValueStatus.Ok, null, string.Join(" ", bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture))), p.Units);
            }
            case ParamType.Str:
            {
                var bytes = ExtractBytes(data, start, len);
                var sb = new StringBuilder();
                foreach (var b in bytes) sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
                return new(r.Id, ValueStatus.Ok, null, sb.ToString(), p.Units);
            }
            case ParamType.Bcd:
            {
                var sb = new StringBuilder();
                for (var bit = start; bit + 4 <= start + len; bit += 4)
                {
                    var nib = (int)ReadBits(data, bit, 4);
                    if (nib > 9) return Fail(r, ValueStatus.DecodeError);
                    sb.Append((char)('0' + nib));
                }
                if (sb.Length == 0) return Fail(r, ValueStatus.DecodeError);
                var text = sb.ToString();
                return new(r.Id, ValueStatus.Ok, double.Parse(text, CultureInfo.InvariantCulture), text, p.Units);
            }
        }

        if (len > 64) return Fail(r, ValueStatus.DecodeError);
        var raw = ReadBits(data, start, len);

        switch (p.Type)
        {
            case ParamType.Enum:
            case ParamType.Bool:
            {
                var key = (long)raw;
                var text = p.Values.TryGetValue(key, out var name) ? name : "0x" + raw.ToString("X2", CultureInfo.InvariantCulture);
                return new(r.Id, ValueStatus.Ok, raw, text, p.Units);
            }
            case ParamType.Int:
            {
                var signed = len == 64 ? (long)raw : (long)(raw << (64 - len)) >> (64 - len);
                return Numeric(r, p, signed);
            }
            default:
                return Numeric(r, p, raw);
        }
    }

    private static DecodedValue Numeric(ReadingDefinition r, ReadingParam p, double raw) =>
        new(r.Id, ValueStatus.Ok, raw * p.Factor + p.Offset, null, p.Units);

    private static DecodedValue Fail(ReadingDefinition r, ValueStatus s) => new(r.Id, s, null, null, null);

    private static ulong ReadBits(ReadOnlySpan<byte> data, int start, int len)
    {
        ulong v = 0;
        for (var i = 0; i < len; i++)
        {
            var bit = start + i;
            v = (v << 1) | (uint)((data[bit / 8] >> (7 - bit % 8)) & 1);
        }
        return v;
    }

    private static byte[] ExtractBytes(ReadOnlySpan<byte> data, int start, int len)
    {
        var count = (len + 7) / 8;
        var result = new byte[count];
        for (var i = 0; i < count; i++)
        {
            var take = Math.Min(8, len - i * 8);
            result[i] = (byte)(ReadBits(data, start + i * 8, take) << (8 - take));
        }
        return result;
    }
}
