using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Shaderless.App.ViewModels;
using Shaderless.App.Views;

namespace Shaderless.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new WorkbenchViewModel(previewMode: Program.IsPreviewRenderMode);
            var win = new MainWindow
            {
                DataContext = vm
            };
            desktop.MainWindow = win;
            desktop.Exit += (_, _) => vm.Dispose();

            if (Program.IsPreviewRenderMode)
            {
                win.Opened += async (_, _) =>
                {
                    await Program.RunPreviewCaptureAsync(win, vm);
                    desktop.Shutdown(0);
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
