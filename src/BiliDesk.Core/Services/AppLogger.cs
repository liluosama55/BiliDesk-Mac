using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// Thread-safe, privacy-sanitized rolling file logger with diagnostic bundle export.
/// </summary>
public static class AppLogger
{
    private static readonly object Gate = new();
    private static readonly Queue<string> RecentLines = new();
    private const int MaxMemoryLines = 600;
    private const long MaxSingleFileBytes = 5 * 1024 * 1024;
    private static bool initialized;

    private static readonly Regex SensitiveKvRegex = new(
        @"(SESSDATA|bili_jct|DedeUserID|DedeUserID__ckMd5|sid|buvid3|buvid4|b_nut|access_key|refresh_token|csrf|token)\s*[=:]\s*([^\s;&"",'\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SensitiveHeaderRegex = new(
        @"(Cookie|Authorization)\s*:\s*([^\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string LogsDir => Path.Combine(AppPaths.DataDir, "logs");

    public static string CurrentLogPath => Path.Combine(LogsDir, $"bilidesk-{DateTime.Now:yyyy-MM-dd}.log");

    public static void Init(string appVersion)
    {
        lock (Gate)
        {
            if (initialized) return;
            initialized = true;
            try
            {
                Directory.CreateDirectory(LogsDir);
                PruneOldLogs();
            }
            catch { }

            CoreDiagnostics.ErrorReported += ex => Error("Core", ex);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex) Error("Unhandled", ex);
                else Error("Unhandled", e.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
            };
            TaskScheduler.UnobservedTaskException += (_, e) => Error("UnobservedTask", e.Exception);
        }

        Info("App", $"=== BiliDesk Mac {appVersion} started | OS={RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}) | .NET={Environment.Version} ===");
    }

    public static void Info(string category, string message) => Write("INFO", category, message);
    public static void Warn(string category, string message) => Write("WARN", category, message);
    public static void Error(string category, string message) => Write("ERROR", category, message);

    public static void Error(string category, Exception ex, string? context = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(context)) sb.Append(context).Append(" | ");
        sb.Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            var stackLines = ex.StackTrace.Split('\n').Take(8);
            sb.Append('\n').Append(string.Join('\n', stackLines.Select(l => "  " + l.TrimEnd())));
        }
        Write("ERROR", category, sb.ToString());
    }

    public static string Sanitize(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string s = SensitiveKvRegex.Replace(input, "$1=[REDACTED]");
        s = SensitiveHeaderRegex.Replace(s, "$1: [REDACTED]");
        return s;
    }

    private static void Write(string level, string category, string message)
    {
        string safe = Sanitize(message).TrimEnd();
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {safe}";
        lock (Gate)
        {
            RecentLines.Enqueue(line);
            while (RecentLines.Count > MaxMemoryLines) RecentLines.Dequeue();

            try
            {
                Directory.CreateDirectory(LogsDir);
                string path = CurrentLogPath;
                if (File.Exists(path) && new FileInfo(path).Length > MaxSingleFileBytes)
                {
                    string rotated = Path.Combine(LogsDir, $"bilidesk-{DateTime.Now:yyyy-MM-dd-HHmmss}.log");
                    File.Move(path, rotated, overwrite: true);
                }
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { /* Logging must never crash the app */ }
        }
    }

    private static void PruneOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogsDir)) return;
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(LogsDir, "*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    public static string GetRecentText(int maxLines = 250)
    {
        lock (Gate)
        {
            if (RecentLines.Count == 0) return "(本次运行暂无日志记录)";
            return string.Join(Environment.NewLine, RecentLines.TakeLast(Math.Max(1, maxLines)));
        }
    }

    public static string BuildDiagnosticBundle(string appVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine("BiliDesk Mac Diagnostic Log Bundle");
        sb.AppendLine($"Exported At : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"App Version : {appVersion}");
        sb.AppendLine($"OS          : {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime     : .NET {Environment.Version}");
        sb.AppendLine($"Data Dir    : {AppPaths.DataDir}");
        sb.AppendLine($"Logs Dir    : {LogsDir}");
        sb.AppendLine("============================================================");
        sb.AppendLine();

        // Sanitized settings summary
        sb.AppendLine("--- Settings Summary ---");
        try
        {
            var s = SettingsStore.Instance;
            var summary = new
            {
                s.ThemeMode,
                s.UiScalePercent,
                s.MacReduceMotion,
                s.MacCompactCapsuleNav,
                s.PreferredQualityQn,
                s.NoLogin1080P,
                s.CdnMode,
                s.CdnManualId,
                s.BlockPcdn,
                s.DanmakuEnabled,
                s.DanmakuAreaPercent,
                s.DanmakuOpacityPercent,
                s.DanmakuFontScalePercent,
                s.DanmakuSpeedLevel,
                s.PlayerChromeHideSeconds,
                s.MacShortVideoCache,
                s.MacReportCloudHistory,
                s.SponsorBlockEnabled,
                s.CloseToTray,
                LoggedIn = SessionManager.Instance.HasLogin
            };
            sb.AppendLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            sb.AppendLine("Failed to serialize settings: " + ex.Message);
        }
        sb.AppendLine();

        // Recent log files (up to 300 KB from the latest 2 log files)
        sb.AppendLine("--- Application & Player Logs ---");
        try
        {
            if (Directory.Exists(LogsDir))
            {
                var files = Directory.EnumerateFiles(LogsDir, "*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Take(2)
                    .Reverse()
                    .ToList();

                const int maxChars = 300_000;
                var logsContent = new StringBuilder();
                foreach (var file in files)
                {
                    logsContent.AppendLine($"### File: {Path.GetFileName(file)}");
                    string text = Sanitize(File.ReadAllText(file, Encoding.UTF8));
                    logsContent.AppendLine(text);
                }
                string all = logsContent.ToString();
                if (all.Length > maxChars)
                {
                    sb.AppendLine($"[Truncated to last {maxChars} characters]");
                    sb.AppendLine(all[^maxChars..]);
                }
                else if (all.Length > 0)
                {
                    sb.AppendLine(all);
                }
                else
                {
                    sb.AppendLine(GetRecentText(MaxMemoryLines));
                }
            }
            else
            {
                sb.AppendLine(GetRecentText(MaxMemoryLines));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("Failed to read log files: " + ex.Message);
            sb.AppendLine(GetRecentText(MaxMemoryLines));
        }

        return sb.ToString();
    }

    public static void ExportToFile(string destinationPath, string appVersion)
    {
        string bundle = BuildDiagnosticBundle(appVersion);
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(destinationPath, bundle, Encoding.UTF8);
        Info("App", $"Exported diagnostic log bundle to {Path.GetFileName(destinationPath)} ({bundle.Length} chars)");
    }
}
