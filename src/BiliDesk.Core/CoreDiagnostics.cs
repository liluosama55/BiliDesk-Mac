namespace BiliDesk;

/// <summary>UI-independent error reporting; handlers run on the calling thread. No credentials are logged to disk.</summary>
public static class CoreDiagnostics
{
    public static event Action<Exception>? ErrorReported;
    public static void ReportError(Exception error)
    {
        System.Diagnostics.Debug.WriteLine(error.GetType().Name + ": " + error.Message);
        try { ErrorReported?.Invoke(error); } catch { /* Diagnostics must not break API operations. */ }
    }
}
