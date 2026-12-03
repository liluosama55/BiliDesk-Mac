namespace BiliDesk.Services;

/// <summary>Process-level single-instance lock scoped to AppPaths.DataDir so tests remain isolated.</summary>
public static class SingleInstance
{
    private static FileStream? _lockStream;

    public static bool TryAcquire()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var lockPath = Path.Combine(AppPaths.DataDir, "app.lock");
            _lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var writer = new StreamWriter(_lockStream, leaveOpen: true);
            _lockStream.SetLength(0);
            writer.Write(Environment.ProcessId.ToString());
            writer.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static void Release()
    {
        try { _lockStream?.Dispose(); } catch { }
        _lockStream = null;
    }
}
