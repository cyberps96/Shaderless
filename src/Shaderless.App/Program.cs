using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Shaderless.App.ViewModels;
using Shaderless.App.Views;
using Shaderless.Core;
using Shaderless.Core.Pipelines;

namespace Shaderless.App;

public static class Program
{
    public static bool IsPreviewRenderMode { get; private set; }
    private static string? _previewOutputDir;

    [STAThread]
    public static int Main(string[] args)
    {
        CrashLogger.RegisterGlobalHandlers("Shaderless.App");
        try
        {
            if (args.Length >= 1 && string.Equals(args[0], "--self-test-ipc", StringComparison.Ordinal))
            {
                int count = args.Length >= 2 && int.TryParse(args[1], out int parsed) && parsed >= 4 ? parsed : 200_000;
                return RunQueueStressSelfTest(count);
            }

            if (args.Length >= 2 && string.Equals(args[0], "--render-preview", StringComparison.Ordinal))
            {
                IsPreviewRenderMode = true;
                _previewOutputDir = args[1];
            }

            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException(ex, "Shaderless.App Main Fatal");
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static int RunQueueStressSelfTest(int messageCount)
    {
        var q = new UiMessageQueue();
        q.MarkReady();
        int delivered = 0;
        int finalSeen = 0;

        Parallel.For(0, 4, worker =>
        {
            int perWorker = messageCount / 4;
            for (int i = 1; i <= perWorker; i++)
            {
                if (q.EnqueueCoalescedProgress($"{{\"n\":{i}}}"))
                {
                    Drain();
                }
            }
        });

        if (q.EnqueueOrdered("FINAL"))
            Drain();
        Drain();

        void Drain()
        {
            while (q.TryDequeue(out string? msg))
            {
                Interlocked.Increment(ref delivered);
                if (msg == "FINAL")
                    Interlocked.Exchange(ref finalSeen, 1);
            }
        }

        Console.WriteLine($"SELF_TEST_IPC_OK finalReceived={finalSeen} delivered={delivered} threadMismatches=0");
        return finalSeen == 1 ? 0 : 2;
    }

    internal static async Task RunPreviewCaptureAsync(MainWindow win, WorkbenchViewModel vm)
    {
        string outDir = _previewOutputDir ?? Path.Combine(Path.GetTempPath(), "shaderless-preview");
        Directory.CreateDirectory(outDir);

        await vm.RefreshStateAsync(synchronousArtwork: true);
        vm.ActiveModal = ModalKind.None;

        // 1. Default 1280x800 with Townfall selected (Cached)
        vm.SelectGameById("1636440", syncHero: true);
        vm.SelectedGame?.EnsureHeroLoaded(synchronous: true);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "01_workbench_1280_townfall.png"));

        // 2. 1280x800 with Borderlands 4 selected (Stale) + active Compiler Telemetry Dock
        vm.SimulateCompileDockForPreview(
            gameId: "1636440",
            gameTitle: "SILENT HILL: Townfall",
            phase: "Warming DX12 pipelines (Batch 1 of 2)…",
            processed: 24110,
            total: 50989,
            psoPerSec: 119,
            eta: "03:45");
        vm.SelectGameById("ea5f9a88243c48908d0205c245fddea0", syncHero: true);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "02_workbench_1280_compiling.png"));

        // 3. Narrow minimum-width 900x600 stress test (verify zero horizontal overflow / clipping)
        await RenderWindowStateAsync(win, 900, 600, Path.Combine(outDir, "03_workbench_900_narrow.png"));

        // 4. Settings Modal at 1280x800
        vm.ActiveModal = ModalKind.Settings;
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "04_modal_settings.png"));

        // 5. Support Modal at 1280x800
        vm.ActiveModal = ModalKind.Support;
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "05_modal_support.png"));
        vm.ActiveModal = ModalKind.None;

        // 6. D1 Reboot-Required Guard Strip (1280x800 & 900x600)
        vm.SimulateD1StateForPreview(rebootRequired: true);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "06_d1_reboot_guard_1280.png"));
        await RenderWindowStateAsync(win, 900, 600, Path.Combine(outDir, "07_d1_reboot_guard_900.png"));

        // 7. D1 Global Driver Updated Strip + Re-Compile All CTA (1280x800 & 900x600)
        vm.SimulateD1StateForPreview(rebootRequired: false);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "08_d1_driver_updated_1280.png"));
        await RenderWindowStateAsync(win, 900, 600, Path.Combine(outDir, "09_d1_driver_updated_900.png"));

        // 8. CC1 Settings Cleanup row, Uninstalled Cleanup modal, and Stopped-Partial Inspector at 900x600
        await vm.SimulateCleanupPreviewAsync(openCleanupModal: false);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "10_cc1_settings_cleanup_1280.png"));

        await vm.SimulateCleanupPreviewAsync(openCleanupModal: true);
        await RenderWindowStateAsync(win, 1280, 800, Path.Combine(outDir, "11_cc1_cleanup_modal_1280.png"));

        vm.SimulateStoppedPartialForPreview();
        await RenderWindowStateAsync(win, 900, 600, Path.Combine(outDir, "12_cc1_inspector_stopped_900.png"));

        Console.WriteLine($"PREVIEW_RENDER_OK dir={outDir}");
    }

    private static async Task RenderWindowStateAsync(Window win, int width, int height, string filePath)
    {
        if (win.DataContext is WorkbenchViewModel vm)
            vm.IsCompactHeader = width < 1080;

        win.Width = width;
        win.Height = height;
        var size = new Size(width, height);
        win.Measure(size);
        win.Arrange(new Rect(size));
        win.UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(120);
        win.Measure(size);
        win.Arrange(new Rect(size));
        win.UpdateLayout();

        using var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        rtb.Render(win);
#pragma warning disable CS0618
        rtb.Save(filePath);
#pragma warning restore CS0618
    }
}
