using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Shaderless.App.ViewModels;

namespace Shaderless.App.Views;

public partial class MainWindow : Window
{
    private bool _allowCloseAfterStop;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        Closing += OnWindowClosing;
        SizeChanged += (_, args) =>
        {
            if (Vm != null)
                Vm.IsCompactHeader = args.NewSize.Width < 1080;
        };
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowCloseAfterStop && Vm is { IsDockCompiling: true } vm)
        {
            e.Cancel = true;
            vm.RequestStopCompileAndCloseWindow(() =>
            {
                _allowCloseAfterStop = true;
                Close();
            });
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is WorkbenchViewModel vm)
        {
            vm.CopyToClipboardRequested = async text =>
            {
                try
                {
                    if (Clipboard != null)
                        await Clipboard.SetTextAsync(text);
                }
                catch { }
            };
        }
    }

    private WorkbenchViewModel? Vm => DataContext as WorkbenchViewModel;

    private void OnLibraryRowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GameRowViewModel row } && Vm != null)
        {
            Vm.SelectedGame = row;
        }
    }

    private void OnInspectorPrimaryClicked(object? sender, RoutedEventArgs e) =>
        Vm?.PrimaryActionCommand.Execute(null);

    private void OnInspectorRecordedOnlyClicked(object? sender, RoutedEventArgs e) =>
        Vm?.CompileRecordedOnlyCommand.Execute(null);

    private void OnInspectorPlayClicked(object? sender, RoutedEventArgs e) =>
        Vm?.PlaySelectedCommand.Execute(null);

    private void OnInspectorToggleRecorderClicked(object? sender, RoutedEventArgs e) =>
        Vm?.ToggleRecorderCommand.Execute(null);

    private void OnInspectorOpenFolderClicked(object? sender, RoutedEventArgs e) =>
        Vm?.OpenSelectedFolderCommand.Execute(null);

    private void OnInspectorClearCacheClicked(object? sender, RoutedEventArgs e) =>
        Vm?.RequestClearSelectedCacheCommand.Execute(null);

    private void OnInspectorResetGameClicked(object? sender, RoutedEventArgs e) =>
        Vm?.RequestResetSelectedGameCommand.Execute(null);

    private void OnCopyCryptoClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CryptoSupportItem item } && Vm != null)
        {
            Vm.CopyCryptoCommand.Execute(item);
        }
    }

    private void OnModalBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        Vm?.CloseActiveModal();
    }

    private void OnModalDialogPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnCustomCacheLostFocus(object? sender, RoutedEventArgs e)
    {
        Vm?.CommitCustomCacheGb();
    }

    private void OnCustomCacheKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Vm?.CommitCustomCacheGb();
            Focus();
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = Vm;
        if (vm == null) return;

        if (e.Key == Key.Escape)
        {
            if (vm.IsAnyModalOpen)
            {
                vm.CloseActiveModal();
                e.Handled = true;
                return;
            }
            if (vm.HasSearchQuery)
            {
                vm.SearchQuery = string.Empty;
                Focus();
                e.Handled = true;
                return;
            }
        }

        if (vm.IsAnyModalOpen)
            return;

        bool inTextInput = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;

        if (!inTextInput && e.Key == Key.OemQuestion)
        {
            SearchBox?.Focus();
            e.Handled = true;
            return;
        }

        if (!inTextInput && e.Key == Key.Down)
        {
            vm.SelectAdjacentRow(1);
            e.Handled = true;
        }
        else if (!inTextInput && e.Key == Key.Up)
        {
            vm.SelectAdjacentRow(-1);
            e.Handled = true;
        }
    }
}
