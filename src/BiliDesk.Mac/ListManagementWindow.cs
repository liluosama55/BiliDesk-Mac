using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public sealed class ListManagementWindow : Window
{
    public ListManagementWindow(ApiClient api,string section,List<VideoItem> items,long? folderId,Func<Task> refresh)
    {
        Title = section + " · 管理本页"; Width = 660; Height = 650; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(20) }; var buttons = new WrapPanel(); DockPanel.SetDock(buttons,Dock.Bottom); root.Children.Add(buttons);
        var body = new StackPanel { Spacing = 12 }; root.Children.Add(new ScrollViewer { Content = body });
        var message = new TextBlock { Text = "仅处理本页勾选项；移除和清空均会再确认。", TextWrapping = Avalonia.Media.TextWrapping.Wrap }; body.Children.Add(message);
        var selections = new List<(CheckBox box,VideoItem item)>(); foreach (var item in items) { var box = new CheckBox { Content = item.Title, MaxWidth = 590 }; body.Children.Add(box); selections.Add((box,item)); }
        var all = new Button { Content = "全选本页", Margin = new Thickness(0,8,8,0) }; all.Click += (_,_) => { foreach (var s in selections) s.box.IsChecked = true; }; buttons.Children.Add(all);
        var remove = new Button { Content = "移除所选", Margin = new Thickness(0,8,8,0) }; buttons.Children.Add(remove);
        remove.Click += async (_,_) => {
            var selected = selections.Where(s => s.box.IsChecked == true).Select(s => s.item).ToList(); if (selected.Count == 0) { message.Text = "先勾选视频"; return; }
            if (!await Confirm(this,$"从{section}移除所选 {selected.Count} 项？")) return;
            remove.IsEnabled = false; try {
                if (section == "收藏" && folderId.HasValue) { var ids = new List<long>(); foreach (var v in selected) { long aid = v.Aid; if (aid <= 0) { var d = await api.GetVideoAsync(v.Bvid); if (!d.ok || d.data is null) throw new InvalidOperationException(d.err); aid = d.data.Aid; } ids.Add(aid); } var r = await api.BatchDelFavResourcesAsync(folderId.Value,ids); if (!r.ok) throw new InvalidOperationException(r.err); }
                else foreach (var v in selected) { long aid = v.Aid; if (aid <= 0 && !v.IsLive) { var d = await api.GetVideoAsync(v.Bvid); if (!d.ok || d.data is null) throw new InvalidOperationException(d.err); aid = d.data.Aid; } var r = section == "历史" ? await api.DeleteHistoryAsync(v.IsLive ? v.RoomId : aid,v.IsLive ? ContentKind.Live : ContentKind.Video) : await api.RemoveWatchLaterAsync(aid); if (!r.ok) throw new InvalidOperationException(r.err); }
                await refresh(); Close();
            } catch (Exception ex) { message.Text = "部分操作可能已生效，请刷新核对：" + ex.Message; } finally { remove.IsEnabled = true; }
        };
        if (section is "历史" or "稍后再看") { var clear = new Button { Content = "清空全部" ,Margin = new Thickness(0,8,0,0) }; buttons.Children.Add(clear); clear.Click += async (_,_) => {
            if (!await Confirm(this,$"清空账号的全部{section}？此操作不限于当前页。")) return;
            clear.IsEnabled = false; try { var r = section == "历史" ? await api.ClearHistoryAsync() : await api.ClearWatchLaterAsync(); if (!r.ok) throw new InvalidOperationException(r.err); await refresh(); Close(); } catch (Exception ex) { message.Text = ex.Message; } finally { clear.IsEnabled = true; }
        }; }
        Content = MacTheme.WrapDialog(this, root, Title);
    }
    internal static async Task<bool> Confirm(Window owner,string text)
    {
        var window = new Window { Title = "确认操作", Width = 470, Height = 210, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Spacing = 20, Margin = new Thickness(24) }; body.Children.Add(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 }; var cancel = new Button { Content = "取消" }; cancel.Click += (_,_) => window.Close(false); var yes = new Button { Content = "确认" }; yes.Click += (_,_) => window.Close(true); buttons.Children.Add(cancel); buttons.Children.Add(yes); body.Children.Add(buttons); window.Content = MacTheme.Wrap(new ScrollViewer { Content = body });
        return await window.ShowDialog<bool>(owner);
    }
}
