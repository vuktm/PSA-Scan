namespace PsaScan.Core.Database;

/// <param name="ShortName">Optional <c>shortName</c> from vehicle.json.</param>
public record VehicleProfile(
    string Id,
    string Name,
    IReadOnlyList<string> VinPatterns,
    IReadOnlyList<ModuleDefinition> Modules,
    string? ShortName = null)
{
    /// <summary>The model name used in recording names (e.g. "C4 Picasso"); the full <see cref="Name"/> when vehicle.json has no <c>shortName</c>.</summary>
    public string DisplayShortName => string.IsNullOrWhiteSpace(ShortName) ? Name : ShortName;
}
