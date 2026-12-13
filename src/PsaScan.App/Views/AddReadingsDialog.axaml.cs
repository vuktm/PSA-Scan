using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PsaScan.Presentation.LiveData;

namespace PsaScan.App.Views;

/// <summary>The Add readings dialog. Closes with true (Add) or false (Cancel); the picks are in the view-model's SelectedIds.</summary>
public partial class AddReadingsDialog : Window
{
    /// <summary>For the XAML designer only.</summary>
    public AddReadingsDialog() : this(new AddReadingsViewModel(Array.Empty<AddReadingsModule>())) { }

    public AddReadingsDialog(AddReadingsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Opened += (_, _) => SearchBox.Focus();
        // Enter after typing a search must not press the default Add button (it would add and close at once).
        SearchBox.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) e.Handled = true; }, RoutingStrategies.Tunnel);
    }

    private void OnAdd(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
