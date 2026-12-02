using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>Portable settings; visual preferences are plain data, with no UI framework dependency.</summary>
public sealed class SettingsStore : AppSettings
{
    public static SettingsStore Instance { get; private set; } = new();
    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");
    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
            if (loaded is not null)
                foreach (var property in typeof(AppSettings).GetProperties())
                    if (property.CanRead && property.CanWrite) property.SetValue(this, property.GetValue(loaded));
        }
        catch (Exception error) { CoreDiagnostics.ReportError(error); }
    }
    public void Save()
    {
        try { PrivateFile.WriteAllText(FilePath, JsonSerializer.Serialize<AppSettings>(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception error) { CoreDiagnostics.ReportError(error); }
    }
    public void Flush() => Save();
}
