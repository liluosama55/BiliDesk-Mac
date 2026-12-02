namespace BiliDesk.Services;

/// <summary>Portable application paths. Set BILIDESK_DATA_DIR before initialization for isolated tests.</summary>
public static class AppPaths
{
    private static string? _dataDir;
    public static string DataDir { get { if (_dataDir is null) Init(); return _dataDir!; } }
    public static string CacheRoot => DataDir;
    public static string DefaultCacheRoot => DataDir;
    public static string CacheDir => Path.Combine(DataDir, "imgcache");
    public static string VideoCacheDir => Path.Combine(DataDir, "vcache");
    public static string LogFile => Path.Combine(DataDir, "errors.txt");
    private static string? _downloadDir;
    public static string DefaultDownloadDir => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BILIDESK_DATA_DIR"))
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        : Path.Combine(DataDir, "downloads");
    public static string DownloadDir => _downloadDir ?? DefaultDownloadDir;

    public static void Init()
    {
        var configured = Environment.GetEnvironmentVariable("BILIDESK_DATA_DIR");
        _dataDir = Path.GetFullPath(!string.IsNullOrWhiteSpace(configured) ? configured :
            OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "BiliDeskMac")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BiliDeskMac"));
        Directory.CreateDirectory(_dataDir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(VideoCacheDir);
    }
    public static string ResetCacheRoot() { Directory.CreateDirectory(CacheDir); Directory.CreateDirectory(VideoCacheDir); return CacheRoot; }
    public static string? NormalizeDir(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
    public static string? NormalizeCacheRoot(string? path) => NormalizeDir(path);
    public static string SetDownloadDir(string? path) { _downloadDir = NormalizeDir(path); Directory.CreateDirectory(DownloadDir); return DownloadDir; }
}
