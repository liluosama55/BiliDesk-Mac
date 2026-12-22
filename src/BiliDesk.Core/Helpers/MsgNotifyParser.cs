using System.Globalization;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Helpers;

public static class MsgNotifyParser
{
    public static bool TryParse(int msgType, string content, MsgItem item)
    {
        if (msgType == 2) return false;
        bool official = msgType is >= 10 and <= 14;
        string title = "", cover = "", link = "";
        var lines = new List<string>();

        void Read(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray()) Read(child);
                return;
            }
            if (node.ValueKind == JsonValueKind.String)
            {
                lines.Add(node.GetString()!.Trim());
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;
            foreach (var field in node.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String)
                {
                    Read(field.Value);
                    continue;
                }
                string value = field.Value.GetString()!.Trim();
                if (value.Length == 0) continue;
                switch (field.Name)
                {
                    case "title" when title.Length == 0: title = value; break;
                    case "title": case "text": case "content": case "body": case "desc":
                        lines.Add(value);
                        break;
                    case "thumb": case "cover": case "image":
                        if (cover.Length == 0) cover = UrlUtil.Normalize(value);
                        break;
                    case "link": case "uri": case "url": case "jump_url":
                        if (link.Length == 0) link = value.StartsWith("//") ? "https:" + value : value;
                        break;
                }
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (!official && (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Any(p => p.Name is "title" or "text" or "modules" or "thumb" or "link" or "uri")))
                return false;
            Read(root);
        }
        catch (JsonException)
        {
            if (!official) return false;
            if (!content.TrimStart().StartsWith('{')) lines.Add(content.Trim());
        }

        item.IsOfficialNotify = true;
        item.NotifyTitle = title;
        item.NotifyBody = string.Join("\n", lines.Where(s => s.Length > 0 && s != title).Distinct());
        item.NotifyCover = cover;
        item.NotifyLink = link;
        var preview = title.Length > 0 ? title : item.NotifyBody.ReplaceLineEndings(" ");
        var elements = new StringInfo(preview);
        item.Text = preview.Length == 0 ? "[官方通知]" :
            elements.LengthInTextElements > 48 ? elements.SubstringByTextElements(0, 48) + "…" : preview;
        return true;
    }
}
