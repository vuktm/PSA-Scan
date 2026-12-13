using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PsaScan.App.Views;
using PsaScan.Presentation;

namespace PsaScan.App.Tests;

public class MainWindowTests
{
    private static MainWindow ShowWindow(ShellViewModel? shell = null)
    {
        var window = new MainWindow(shell ?? TestShell.Build());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    [AvaloniaFact]
    public void MainWindow_ShowsSidebarInOrder()
    {
        var window = ShowWindow();
        var nav = Find<ListBox>(window, "NavList");

        var titles = nav.Items.Cast<NavItem>().Select(n => n.Title);
        titles.Should().Equal("Vehicle", "Faults", "Live data", "Coding", "Service", "Docs", "Log", "Settings");

        var enabled = Enumerable.Range(0, nav.ItemCount)
            .Select(i => nav.ContainerFromIndex(i)!.IsEnabled).ToList();
        enabled.Should().Equal(true, true, true, false, false, true, true, true);
        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_DocsPage_ShowsPlaceholder()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.Title == "Docs");
        Dispatcher.UIThread.RunJobs();

        var page = Find<Panel>(window, "DocsPage");
        page.IsEffectivelyVisible.Should().BeTrue();
        page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Should().Contain("Docs");
        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_ChipSaysNotConnected()
    {
        var window = ShowWindow();
        Find<TextBlock>(window, "ChipText").Text.Should().Be("Not connected");
        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_ChipSaysConnected_WithSimulator()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = TestShell.Build();
            var window = ShowWindow(shell);
            shell.Connection.AdapterKind = AdapterKind.Simulator;
            await shell.Connection.ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Find<TextBlock>(window, "ChipText").Text.Should().Be("Connected – Simulator");
            Find<Border>(window, "Chip").Classes.Should().Contain("connected");

            await shell.Connection.DisconnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Find<TextBlock>(window, "ChipText").Text.Should().Be("Not connected");
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }
        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void MainWindow_HasNoBindingErrors()
    {
        var sink = new BindingErrorSink();
        var previous = Logger.Sink;
        Logger.Sink = sink;
        try
        {
            var shell = TestShell.Build();
            var window = ShowWindow(shell);
            // Visit every enabled page so each one's bindings are exercised while visible.
            foreach (var item in shell.NavItems.Where(n => n.IsEnabled))
            {
                shell.SelectedNav = item;
                Dispatcher.UIThread.RunJobs();
            }
            window.Close();
        }
        finally
        {
            Logger.Sink = previous;
        }

        sink.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Settings_ThemeToggle_SwitchesToDark()
    {
        var shell = TestShell.Build();
        var window = ShowWindow(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.Title == "Settings");
        Dispatcher.UIThread.RunJobs();
        try
        {
            Find<RadioButton>(window, "ThemeDark").IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            Application.Current!.RequestedThemeVariant.Should().Be(ThemeVariant.Dark);
        }
        finally
        {
            Find<RadioButton>(window, "ThemeSystem").IsChecked = true;
            window.Close();
        }
        Application.Current!.RequestedThemeVariant.Should().Be(ThemeVariant.Default);
    }

    [Fact]
    public void CompositionRoot_LoadsRealData()
    {
        var shell = TestShell.Build();
        shell.Connection.Vehicles.Select(v => v.Name).Should().Contain("Citroën C4 Picasso II (B78)");
    }
}
