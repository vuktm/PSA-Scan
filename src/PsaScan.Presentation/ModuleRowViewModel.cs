using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsaScan.Core.Database;
using PsaScan.Core.Scanning;

namespace PsaScan.Presentation;

public partial class ModuleRowViewModel : ObservableObject
{
    private readonly Action<ModuleRowViewModel, ScannedFault>? _openDocs;

    public ModuleRowViewModel(ModuleDefinition module, Action<ModuleRowViewModel, ScannedFault>? openDocs = null)
    {
        Module = module;
        _openDocs = openDocs;
    }

    /// <summary>Clicking a fault code: show the workshop documents for it.</summary>
    [RelayCommand]
    private void OpenDocs(ScannedFault? fault)
    {
        if (fault is not null) _openDocs?.Invoke(this, fault);
    }

    public ModuleDefinition Module { get; }
    public string Name => Module.Name;
    public bool IsUnverified => !Module.Verified;

    [ObservableProperty] private string statusText = "Waiting…";
    [ObservableProperty] private int faultCount;
    [ObservableProperty] private IReadOnlyList<ScannedFault> faults = Array.Empty<ScannedFault>();
    /// <summary>The faults as rows of the expanded view (each can hold its snapshot).</summary>
    [ObservableProperty] private IReadOnlyList<FaultRowViewModel> faultRows = Array.Empty<FaultRowViewModel>();
    [ObservableProperty] private bool isSelected;

    /// <summary>Same words as the saved report.</summary>
    public void Update(ModuleScanResult r)
    {
        Faults = r.Faults;
        FaultRows = r.Faults.Select(f => new FaultRowViewModel(this, f)).ToList();
        FaultCount = r.Faults.Count;
        StatusText = r.Status switch
        {
            ModuleScanStatus.Ok => "No faults",
            ModuleScanStatus.FaultsFound => $"{r.Faults.Count} fault(s)",
            ModuleScanStatus.NoResponse => "No response",
            ModuleScanStatus.Error => $"Error: {r.Message}",
            ModuleScanStatus.Unsupported => $"Not supported: {r.Message}",
            ModuleScanStatus.NotScanned => $"Not scanned: {r.Message}",
            _ => r.Status.ToString(),
        };
    }

    public void Reset()
    {
        Faults = Array.Empty<ScannedFault>();
        FaultRows = Array.Empty<FaultRowViewModel>();
        FaultCount = 0;
        StatusText = "Waiting…";
    }
}
