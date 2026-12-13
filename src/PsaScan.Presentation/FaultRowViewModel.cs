using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Core.Scanning;

namespace PsaScan.Presentation;

/// <summary>One value of a fault snapshot as shown under the fault. Always from PSA-RE, so always ⚠.</summary>
public record SnapshotValueRow(string Name, string Value)
{
    public bool IsUnverified => true;
}

/// <summary>One fault in an expanded module row, with its snapshot (freeze frame) once read.</summary>
public partial class FaultRowViewModel : ObservableObject
{
    public FaultRowViewModel(ModuleRowViewModel module, ScannedFault fault)
    {
        Module = module;
        Fault = fault;
    }

    public ModuleRowViewModel Module { get; }
    public ScannedFault Fault { get; }

    /// <summary>Only engine faults have a snapshot we know how to read.</summary>
    public bool IsEngineFault => Module.Module.Id == FaultsViewModel.EngineModule;

    public ObservableCollection<SnapshotValueRow> Snapshot { get; } = new();

    /// <summary>"" before reading, then "Reading snapshot…", the heading above the values, or "No snapshot (none stored or no answer)".</summary>
    [ObservableProperty] private string snapshotStatus = "";

    /// <summary>Tooltip of the Show snapshot button (also says why it is disabled).</summary>
    [ObservableProperty] private string snapshotTip = "";

    internal void ShowSnapshot(IEnumerable<SnapshotValueRow> values, string status)
    {
        Snapshot.Clear();
        foreach (var v in values) Snapshot.Add(v);
        SnapshotStatus = status;
    }
}
