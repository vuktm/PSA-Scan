using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using PsaScan.App.Services;
using PsaScan.Presentation.LiveData;

namespace PsaScan.App.Views;

public partial class LiveDataPage : UserControl
{
    private TopLevel? _top;

    public LiveDataPage()
    {
        InitializeComponent();
        ShowAddReadings = vm => new DialogService(() => TopLevel.GetTopLevel(this) as Window).ShowAddReadingsAsync(vm);
    }

    /// <summary>Shows the Add readings dialog; true = Add. Tests replace it.</summary>
    public Func<AddReadingsViewModel, Task<bool>> ShowAddReadings { get; set; }

    private LiveDataViewModel? Vm => DataContext as LiveDataViewModel;

    // ---- M key: a marker while recording ------------------------------------------------------------------

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _top = TopLevel.GetTopLevel(this);
        _top?.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _top?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        _top = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>M adds a marker, only while this page is shown and recording, and not while typing in a text box.</summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.M || e.KeyModifiers != KeyModifiers.None || !IsEffectivelyVisible) return;
        if (_top?.FocusManager?.GetFocusedElement() is TextBox) return;
        if (Vm is not { IsRecording: true } vm || !vm.MarkCommand.CanExecute(null)) return;
        vm.MarkCommand.Execute(null);
        e.Handled = true;
    }

    // ---- buttons and the table ----------------------------------------------------------------------------

    private async void OnAddReadings(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var dialog = vm.CreateAddReadings();
        try
        {
            if (await ShowAddReadings(dialog)) vm.AddReadings(dialog.SelectedIds);
        }
        catch (Exception ex)
        {
            vm.StatusText = $"Could not open Add readings: {ex.Message}";
        }
    }

    /// <summary>The view-model decides (at most 4 on the graph); the tick then shows what it decided.</summary>
    private void OnGraphTick(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: LiveReadingRowViewModel row } box || Vm is not { } vm) return;
        vm.ToggleGraphCommand.Execute(row);
        box.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsGraphed);
    }

    private void OnMarkChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: LiveReadingRowViewModel row }) Vm?.ToggleCheckedCommand.Execute(row);
    }

    private void OnRemoveRow(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: LiveReadingRowViewModel row }) Vm?.RemoveRowCommand.Execute(row);
    }
}
