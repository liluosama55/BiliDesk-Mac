using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Themes.Fluent;
using BiliDesk.Services;

namespace BiliDesk.Mac;
internal static class PlayerProcessManager
{
    private static readonly object Gate = new();
    private static readonly HashSet<int> Pids = new();

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    public static void Track(Process process)
    {
        int pid;
        try { pid = process.Id; } catch { return; }
        lock (Gate) { Pids.Add(pid); }
    }

    public static void Untrack(int pid)
    {
        lock (Gate) { Pids.Remove(pid); }
    }

    public static void TerminateAll()
    {
        int[] snapshot;
        lock (Gate) { snapshot = Pids.ToArray(); Pids.Clear(); }
        if (snapshot.Length == 0) return;
        foreach (int pid in snapshot)
        {
            try { if (!OperatingSystem.IsWindows()) kill(pid, 15); } catch { }
        }
        var deadline = DateTime.UtcNow.AddMilliseconds(600);
        foreach (int pid in snapshot)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                int waitMs = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!proc.WaitForExit(waitMs))
                {
                    if (!OperatingSystem.IsWindows()) kill(pid, 9);
                    else proc.Kill(entireProcessTree: true);
                }
            }
            catch { /* already exited */ }
        }
    }
}
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppPaths.Init();
        AppLogger.Init(MacUpdateService.CurrentVersion);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT")) && !SingleInstance.TryAcquire())
        {
            AppLogger.Info("App", "Another instance is already running for this data directory; exiting.");
            return;
        }
        SettingsStore.Instance.Load();
        IncognitoService.Instance.InitializeFromSettings();
        SessionManager.Instance.Load();
        SearchHistoryService.Instance.Load();
        if (!string.IsNullOrWhiteSpace(SettingsStore.Instance.DownloadDir))
        {
            try { AppPaths.SetDownloadDir(SettingsStore.Instance.DownloadDir); }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
        }
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            SettingsStore.Instance.Flush();
            SingleInstance.Release();
        }
    }
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<MacApplication>().UsePlatformDetect()
        .With(new MacOSPlatformOptions
        {
            DisableDefaultApplicationMenuItems = true,
            DisableNativeMenus = false,
            DisableSetProcessName = false
        }).LogToTrace();
}
public sealed class MacApplication : Application
{
    public MacApplication() => Name = "BiliDesk Mac";

    private readonly NativeMenuItem settingsItem = new("设置…") { Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta) };
    private readonly NativeMenuItem hideItem = new("收进菜单栏") { IsEnabled = false };
    private readonly NativeMenuItem quitItem = new("退出 BiliDesk Mac") { Gesture = new KeyGesture(Key.Q, KeyModifiers.Meta) };

    public override void Initialize()
    {
        // Supply the application menu before the native exporter creates a default one.
        var about = new NativeMenuItem("关于 BiliDesk Mac");
        about.Click += (_, _) => MacStatusItem.ShowAbout();
        NativeMenu.SetMenu(this, new NativeMenu
        {
            Items = { about, new NativeMenuItemSeparator(), settingsItem, hideItem, new NativeMenuItemSeparator(), quitItem }
        });
        Styles.Add(new FluentTheme());
        MacTheme.InstallStyles(this);
        ActualThemeVariantChanged += (_, _) => MacTheme.UpdatePalette();
        MacTheme.Apply();
    }
    internal static bool ShouldHideOnClose(WindowCloseReason reason, bool quitting, bool trayAvailable) =>
        reason == WindowCloseReason.WindowClosing && !quitting && trayAvailable &&
        SettingsStore.Instance.CloseToTray &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT"));

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var activation = this.TryGetFeature<IActivatableLifetime>() ?? desktop as IActivatableLifetime;
            var main = new MainWindow { ActivationLifetime = activation };
            desktop.MainWindow = main;
            bool quitting = false;

            void Quit()
            {
                if (quitting) return;
                quitting = true;
                desktop.Shutdown();
            }

            void OnActivated(object? sender, ActivatedEventArgs e)
            {
                if (!quitting && e.Kind == ActivationKind.Reopen) main.ShowMainWindow();
            }

            if (activation is not null) activation.Activated += OnActivated;
            desktop.ShutdownRequested += (_, _) => quitting = true;
            main.Closing += (_, e) =>
            {
                if (ShouldHideOnClose(e.CloseReason, quitting, main.CanHideToTray))
                {
                    e.Cancel = true;
                    main.HideToTray();
                }
            };
            // Wait until Avalonia has removed the closed window before shutting down.
            main.Closed += (_, _) =>
            {
                if (!quitting) Dispatcher.UIThread.Post(Quit);
            };
            desktop.Exit += (_, _) =>
            {
                quitting = true;
                if (activation is not null) activation.Activated -= OnActivated;
                main.StatusItem?.Dispose();
                main.StatusItem = null;
                SettingsStore.Instance.Flush();
                PlayerProcessManager.TerminateAll();
            };

            settingsItem.Click += (_, _) => { main.ShowMainWindow(); main.ShowSettings(); };
            hideItem.Click += (_, _) => main.HideToTray();
            quitItem.Click += (_, _) => Quit();
            NativeMenu.GetMenu(this)!.NeedsUpdate += (_, _) => hideItem.IsEnabled = main.CanHideToTray && main.IsVisible;
            main.InstallWindowMenus();

            // Opened runs on AppKit's main thread. Do not create a second run loop.
            main.Opened += (_, _) =>
            {
                if (main.StatusItem != null || quitting || !OperatingSystem.IsMacOS()) return;
                try
                {
                    var tray = main.StatusItem = new MacStatusItem(main.ShowMainWindow, main.HideToTray, MacStatusItem.OpenFeedback, Quit);
                    hideItem.IsEnabled = tray.IsVisible;
                    AppLogger.Info("Tray", $"NSStatusItem button.image and menu attached; isVisible={tray.IsVisible}");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Tray", ex, "NSStatusItem init failed");
                }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
