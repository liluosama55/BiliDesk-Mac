using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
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
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<MacApplication>().UsePlatformDetect().LogToTrace();
}
public sealed class MacApplication : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        MacTheme.InstallStyles(this);
        ActualThemeVariantChanged += (_, _) => MacTheme.UpdatePalette();
        MacTheme.Apply();
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var main = new MainWindow(); desktop.MainWindow = main; bool quitting = false;
            desktop.ShutdownRequested += (_, _) => { quitting = true; SettingsStore.Instance.Flush(); PlayerProcessManager.TerminateAll(); };
            try
            {
                using var image = typeof(MacApplication).Assembly.GetManifestResourceStream("BiliDeskMac.Tray.png")!;
                var menu = new NativeMenu();
                var show = new NativeMenuItem("显示 BiliDesk");
                show.Click += (_, _) => { main.Show(); main.WindowState = WindowState.Normal; main.Activate(); };
                menu.Items.Add(show);
                var hide = new NativeMenuItem("收进菜单栏");
                hide.Click += (_, _) => main.Hide();
                menu.Items.Add(hide);
                menu.Items.Add(new NativeMenuItemSeparator());
                var quit = new NativeMenuItem("退出 BiliDesk");
                quit.Click += (_, _) => { quitting = true; SettingsStore.Instance.Flush(); PlayerProcessManager.TerminateAll(); desktop.Shutdown(); };
                menu.Items.Add(quit);
                var tray = new TrayIcon { Icon = new WindowIcon(image), ToolTipText = "BiliDesk Mac", Menu = menu, IsVisible = true };
                tray.Clicked += (_, _) => { main.Show(); main.WindowState = WindowState.Normal; main.Activate(); };
                TrayIcon.SetIcons(this, new TrayIcons { tray });
                main.Closing += (_, e) =>
                {
                    if (!quitting && SettingsStore.Instance.CloseToTray && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT")))
                    {
                        e.Cancel = true;
                        main.Hide();
                    }
                };
                desktop.Exit += (_, _) => { SettingsStore.Instance.Flush(); PlayerProcessManager.TerminateAll(); tray.Dispose(); SingleInstance.Release(); };
            }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
