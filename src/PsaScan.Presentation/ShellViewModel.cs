using CommunityToolkit.Mvvm.ComponentModel;
using PsaScan.Presentation.LiveData;

namespace PsaScan.Presentation;

public record NavItem(string Title, bool IsEnabled, string? ToolTip);

public partial class ShellViewModel : ObservableObject
{
    private const string LaterVersion = "Coming in a later version";

    public const string LiveDataTitle = "Live data";

    public ShellViewModel(ConnectionViewModel connection, FaultsViewModel faults, LogViewModel log, DocsViewModel docs,
        LiveDataViewModel liveData)
    {
        Connection = connection;
        LiveData = liveData;
        Faults = faults;
        Log = log;
        Docs = docs;
        NavItems = new[]
        {
            new NavItem("Vehicle", true, null),
            new NavItem("Faults", true, null),
            new NavItem(LiveDataTitle, true, null),
            new NavItem("Coding", false, LaterVersion),
            new NavItem("Service", false, LaterVersion),
            new NavItem("Docs", true, "Workshop documents from ServiceBook"),
            new NavItem("Log", true, null),
            new NavItem("Settings", true, null),
        };
        selectedNav = NavItems[0];

        // Clicking a fault code opens its documents on the Docs page.
        faults.DocsRequested += (_, lookup) =>
        {
            docs.Show(lookup);
            SelectedNav = NavItems.First(n => n.Title == "Docs");
        };
    }

    public ConnectionViewModel Connection { get; }
    public FaultsViewModel Faults { get; }
    public LogViewModel Log { get; }
    public DocsViewModel Docs { get; }
    public LiveDataViewModel LiveData { get; }
    public IReadOnlyList<NavItem> NavItems { get; }

    [ObservableProperty] private NavItem selectedNav;

    /// <summary>
    /// The app is closing: a running recording is saved under its suggested name (no name box), then the connection
    /// is closed, which stops live data and any other operation.
    /// </summary>
    public Task ShutdownAsync()
    {
        LiveData.BeginShutdown();
        return Connection.CloseConnectionAsync();
    }

    /// <summary>Leaving the Live data page stops polling (and closes any recording).</summary>
    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem newValue)
    {
        if (oldValue?.Title == LiveDataTitle && newValue?.Title != LiveDataTitle) _ = LiveData.StopAsync();
    }
}
