namespace PsaScan.Core.LiveData;

public enum ReadingService { Obd01, Kwp21, Uds22 }

public enum ParamType { Uint, Int, Bool, Enum, Bcd, Bytes, Str }

/// <summary>One decoded value inside a record. <c>Bits</c> uses PSA-RE notation (bytes from 1 after the identifier).</summary>
public record ReadingParam(
    string Name, string DisplayName, string Bits, ParamType Type,
    double Factor, double Offset, string? Units, IReadOnlyDictionary<long, string> Values);

/// <summary>
/// A readable record. <c>Identifier</c> is the PID for Obd01, the local id for Kwp21 and the DID for Uds22.
/// <c>RecordLength</c> is the number of data bytes after the identifier; -1 = variable.
/// </summary>
public record ReadingDefinition(
    string Id, string ModuleId, string? EcuModel, string Name, string Group,
    ReadingService Service, ushort Identifier, int RecordLength,
    IReadOnlyList<ReadingParam> Params, string Source, bool Verified, string? Notes);

/// <summary>A static identification record (part number, software version...) read once, not polled.</summary>
public record IdentificationRecord(
    string ModuleId, string EcuModel, ReadingService Service, ushort Identifier,
    IReadOnlyList<ReadingParam> Params);
