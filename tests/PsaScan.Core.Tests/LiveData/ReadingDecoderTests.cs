using FluentAssertions;
using PsaScan.Core.LiveData;

namespace PsaScan.Core.Tests.LiveData;

public class ReadingDecoderTests
{
    private static readonly IReadOnlyDictionary<long, string> NoValues = new Dictionary<long, string>();

    private static ReadingDefinition Def(string bits, ParamType type, double factor = 1, double offset = 0,
        int recordLength = -1, IReadOnlyDictionary<long, string>? values = null, string? units = "u") =>
        new("r", "engine", null, "R", "G", ReadingService.Uds22, 0x1234, recordLength,
            new[] { new ReadingParam("p", "P", bits, type, factor, offset, units, values ?? NoValues) },
            "test", false, null);

    [Fact]
    public void Uint_16_bit_big_endian()
    {
        var data = new byte[12]; data[8] = 0x0B; data[9] = 0xB8;
        var v = ReadingDecoder.Decode(Def("9.7-10.0", ParamType.Uint, 0.1), data);
        v.Status.Should().Be(ValueStatus.Ok);
        v.Number.Should().BeApproximately(300.0, 1e-9);
        v.Units.Should().Be("u");
    }

    [Fact]
    public void Sub_byte_field() =>
        ReadingDecoder.Decode(Def("1.5-1.3", ParamType.Uint), new byte[] { 0b0010_1000 }).Number.Should().Be(5);

    [Fact]
    public void Single_bit_bool_with_names()
    {
        var vals = new Dictionary<long, string> { [0] = "Off", [1] = "On" };
        var d = Def("1.0", ParamType.Bool, values: vals);
        ReadingDecoder.Decode(d, new byte[] { 0x01 }).Text.Should().Be("On");
        ReadingDecoder.Decode(d, new byte[] { 0xFE }).Text.Should().Be("Off");
    }

    [Fact]
    public void Sint_negative() =>
        ReadingDecoder.Decode(Def("2.7-3.0", ParamType.Int, 0.01), new byte[] { 0, 0xFF, 0x38 })
            .Number.Should().BeApproximately(-2.0, 1e-9);

    [Fact]
    public void Offset_applied() =>
        ReadingDecoder.Decode(Def("1.7-1.0", ParamType.Uint, 1, -40), new byte[] { 130 }).Number.Should().Be(90);

    [Fact]
    public void Enum_name_lookup_and_unknown_value()
    {
        var d = Def("1.7-1.0", ParamType.Enum, values: new Dictionary<long, string> { [2] = "Run" });
        ReadingDecoder.Decode(d, new byte[] { 2 }).Text.Should().Be("Run");
        var unk = ReadingDecoder.Decode(d, new byte[] { 7 });
        unk.Text.Should().Be("0x07");
        unk.Number.Should().Be(7);
        unk.Status.Should().Be(ValueStatus.Ok);
    }

    [Fact]
    public void Enum_with_empty_values_gives_hex()
    {
        var v = ReadingDecoder.Decode(Def("1.7-1.0", ParamType.Enum), new byte[] { 0xAB });
        v.Text.Should().Be("0xAB");
        v.Status.Should().Be(ValueStatus.Ok);
    }

    [Fact]
    public void Bcd() =>
        ReadingDecoder.Decode(Def("1.7-2.0", ParamType.Bcd), new byte[] { 0x20, 0x26 }).Text.Should().Be("2026");

    [Fact]
    public void Bytes_hex_text() =>
        ReadingDecoder.Decode(Def("1.7-2.0", ParamType.Bytes), new byte[] { 0x0B, 0xB8 }).Text.Should().Be("0B B8");

    [Fact]
    public void Str_ascii_with_dots_for_nonprintables() =>
        ReadingDecoder.Decode(Def("1.7-n.0", ParamType.Str), new byte[] { 0x41, 0x00, 0x42 }).Text.Should().Be("A.B");

    [Fact]
    public void Range_to_n()
    {
        var v = ReadingDecoder.Decode(Def("2.7-n.0", ParamType.Bytes), new byte[] { 1, 2, 3, 4 });
        v.Text.Should().Be("02 03 04");
        ReadingDecoder.ParseBits("2.7-n.0", 4).Should().Be((8, 24));
    }

    [Fact]
    public void ParseBits_basic()
    {
        ReadingDecoder.ParseBits("9.7-10.0", 12).Should().Be((64, 16));
        ReadingDecoder.ParseBits("1.0", 1).Should().Be((7, 1));
    }

    [Fact]
    public void Short_data_gives_WrongModel_when_record_length_known() =>
        ReadingDecoder.Decode(Def("1.7-1.0", ParamType.Uint, recordLength: 4), new byte[3]).Status.Should().Be(ValueStatus.WrongModel);

    [Fact]
    public void Longer_data_than_record_length_gives_WrongModel() =>
        ReadingDecoder.Decode(Def("1.7-1.0", ParamType.Uint, recordLength: 4), new byte[5]).Status.Should().Be(ValueStatus.WrongModel);

    [Fact]
    public void Field_beyond_data_gives_DecodeError_when_variable_length()
    {
        var v = ReadingDecoder.Decode(Def("5.7-5.0", ParamType.Uint), new byte[3]);
        v.Status.Should().Be(ValueStatus.DecodeError);
        v.Number.Should().BeNull();
    }

    [Fact]
    public void Malformed_bits_gives_DecodeError() =>
        ReadingDecoder.Decode(Def("garbage", ParamType.Uint), new byte[3]).Status.Should().Be(ValueStatus.DecodeError);

    [Fact]
    public void Every_real_B78_reading_decodes_against_zero_record()
    {
        var data = Path.Combine(AppContext.BaseDirectory, "data");
        var catalog = ReadingCatalog.Load(data, Path.Combine(data, "vehicles", "citroen-c4-picasso-b78"));
        var all = new List<ReadingDefinition>(catalog.Standard);
        var dir = Path.Combine(data, "vehicles", "citroen-c4-picasso-b78", "readings");
        foreach (var moduleDir in Directory.GetDirectories(dir))
        {
            var module = Path.GetFileName(moduleDir);
            foreach (var model in catalog.ModelsFor(module))
                all.AddRange(catalog.For(module, model));
        }
        var distinct = all.GroupBy(r => r.Id).Select(g => g.First()).ToList();
        distinct.Count.Should().BeGreaterThan(50);
        foreach (var r in distinct)
        {
            var record = new byte[Math.Max(r.RecordLength, 0)];
            if (r.RecordLength < 0) record = new byte[64];
            var v = ReadingDecoder.Decode(r, record);
            v.Status.Should().Be(ValueStatus.Ok, $"reading {r.Id} ({r.Params[0].Bits}, length {r.RecordLength})");
        }
    }
}
