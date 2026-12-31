using System.Text.Json;
using System.Text.Json.Serialization;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>Portable settings with validation, clamping, change events, and coalesced disk writes.</summary>
public sealed class SettingsStore : AppSettings
{
    public static SettingsStore Instance { get; private set; } = new();
    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _saveGate = new();
    private CancellationTokenSource? _debounceCts;

    public event Action? DanmakuSettingsChanged;
    public event Action? LayoutChanged;
    public event Action? CdnChanged;
    public event Action? DownloadDirChanged;
    public event Action? SponsorBlockChanged;
    public event Action? PlayerChromeChanged;
    public event Action? HoverPreviewDisabled;

    public void SetHoverPreview(bool enabled)
    {
        if (EnableHoverPreview == enabled) return;
        EnableHoverPreview = enabled;
        if (!enabled) HoverPreviewDisabled?.Invoke();
        Save();
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var loaded = doc.RootElement.Deserialize<AppSettings>(JsonOptions);
            if (loaded != null && !doc.RootElement.TryGetProperty(nameof(OnboardingSeen), out _))
                loaded.OnboardingSeen = true;
            if (loaded is not null)
            {
                foreach (var property in typeof(AppSettings).GetProperties())
                    if (property.CanRead && property.CanWrite)
                        property.SetValue(this, property.GetValue(loaded));
            }
        }
        catch (Exception error) { CoreDiagnostics.ReportError(error); }
        finally
        {
            Sanitize();
            if (ReferenceEquals(this, Instance)) IncognitoService.Instance.InitializeFromSettings();
        }
    }

    public void SetFastForwardRate(float value)
    {
        FastForwardRate = Helpers.FastForwardSpeedPolicy.Normalize(value);
        Save();
    }

    public void SetMineDefaultPage(string? value)
    {
        MineDefaultPage = Helpers.MineSectionPreference.Normalize(value);
        Save();
    }

    public void Sanitize()
    {
        FastForwardRate = Helpers.FastForwardSpeedPolicy.Normalize(FastForwardRate);
        MineDefaultPage = Helpers.MineSectionPreference.Normalize(MineDefaultPage);
        if (!Enum.IsDefined(ImageViewerTheme)) ImageViewerTheme = ImageViewerThemeMode.FollowTheme;
        if (DownloadSaveFormat is not ("split" or "audio" or "cover")) DownloadSaveFormat = "mp4";
        if (SkeletonAnimationMode is not ("always" or "never")) SkeletonAnimationMode = "follow";
        ImagePreviewWidth = Math.Clamp(ImagePreviewWidth, 480, 16384);
        ImagePreviewHeight = Math.Clamp(ImagePreviewHeight, 360, 16384);
        MainWindowWidth = Math.Clamp(MainWindowWidth, 880, 16384);
        MainWindowHeight = Math.Clamp(MainWindowHeight, 600, 16384);
        if (MouseBackButton != "XButton2") MouseBackButton = "XButton1";
        MouseForwardButton = MouseBackButton == "XButton1" ? "XButton2" : "XButton1";
        UiScalePercent = Math.Clamp(UiScalePercent, 80, 150);
        UiLineHeightPercent = Math.Clamp(UiLineHeightPercent, 85, 140);
        CardColumns = CardColumns is 0 ? 0 : Math.Clamp(CardColumns, 2, 8);
        PlayerUiStyle = string.Equals(PlayerUiStyle?.Trim(), "classic", StringComparison.OrdinalIgnoreCase) ? "classic" : "web";
        ClassicBarItems = ClassicBarDefaults.Sanitize(ClassicBarItems);
        (PlayerBarCenterItems, PlayerBarRightItems) =
            PlayerBarDefaults.Sanitize(PlayerBarCenterItems, PlayerBarRightItems);
        PlayerVolume = Math.Clamp(PlayerVolume, 0, 100);
        PlayerChromeHideSeconds = Math.Round(Math.Clamp(PlayerChromeHideSeconds, 0.5, 8.0), 1);
        MacCapsuleScalePercent = Math.Clamp(MacCapsuleScalePercent, 75, 140);
        DanmakuAreaPercent = Math.Clamp(DanmakuAreaPercent, 25, 100);
        if (DanmakuTextEffect is not ("heavy_ink" or "outline" or "shadow" or "none"))
            DanmakuTextEffect = "heavy_ink";
        DanmakuOpacityPercent = Math.Clamp(DanmakuOpacityPercent, 20, 100);
        DanmakuFontScalePercent = Math.Clamp(DanmakuFontScalePercent, 50, 300);
        DanmakuSpeedLevel = Math.Clamp(DanmakuSpeedLevel, 0, 4);
        PreferredQualityQn = QualityPreference.Normalize(PreferredQualityQn);
        if (CdnOption.ById(CdnManualId) is null) CdnManualId = CdnOption.Fallback.Id;
        if (!Enum.IsDefined(typeof(AppTheme), ThemeMode)) ThemeMode = AppTheme.System;
        if (!Enum.IsDefined(typeof(PlayerChromeThemeMode), PlayerChromeTheme)) PlayerChromeTheme = PlayerChromeThemeMode.FollowTheme;
        if (!Enum.IsDefined(typeof(CdnSelectMode), CdnMode)) CdnMode = CdnSelectMode.Auto;
        SponsorBlockCategories ??= SponsorCategories.DefaultCsv;
        HiddenSidebarSections ??= new List<string>();
        RecentReplyEmotes ??= new List<string>();
        DanmakuBlockKeywords ??= "";
        AccentColor ??= "";
        UiFontFamily = (UiFontFamily ?? "").Trim();
        MacUpdateChannel = MacUpdateChannel == "preview" ? "preview" : "stable";
        if (string.IsNullOrWhiteSpace(MacUpdateRepository)) MacUpdateRepository = "liluosama55/BiliDesk-Mac";
    }

    public void Save()
    {
        Sanitize();
        lock (_saveGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            try
            {
                PrivateFile.WriteAllText(FilePath, JsonSerializer.Serialize<AppSettings>(this, JsonOptions));
            }
            catch (Exception error) { CoreDiagnostics.ReportError(error); }
        }
    }

    /// <summary>Coalesced background save for high-frequency controls like sliders.</summary>
    public void SaveDebounced(int delayMs = 220)
    {
        Sanitize();
        CancellationToken token;
        lock (_saveGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            token = _debounceCts.Token;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                lock (_saveGate)
                {
                    if (token.IsCancellationRequested) return;
                    PrivateFile.WriteAllText(FilePath, JsonSerializer.Serialize<AppSettings>(this, JsonOptions));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { CoreDiagnostics.ReportError(error); }
        });
    }

    public void Flush() => Save();

    public void NotifyDanmakuChanged() => DanmakuSettingsChanged?.Invoke();
    public void NotifyLayoutChanged() => LayoutChanged?.Invoke();
    public void NotifyDownloadDirChanged() => DownloadDirChanged?.Invoke();
    public void NotifySponsorBlockChanged() => SponsorBlockChanged?.Invoke();
    public void NotifyPlayerChromeChanged() => PlayerChromeChanged?.Invoke();
    public void NotifyCdnChanged()
    {
        CdnService.Instance.InvalidateCache();
        CdnChanged?.Invoke();
    }
}
