using Avalonia;
using Avalonia.Controls;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>Standalone Settings window wrapper (for screenshot/fallback compatibility); MainWindow embeds SettingsView inline.</summary>
public sealed class SettingsWindow : Window
{
    public SettingsWindow(ApiClient api)
    {
        Title = "设置与关于";
        Width = 760;
        Height = 760;
        MinWidth = 560;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var view = new SettingsView(api) { Margin = new Thickness(22, 14, 22, 16) };
        Content = MacTheme.WrapDialog(this, view, "设置与关于");
    }
}
