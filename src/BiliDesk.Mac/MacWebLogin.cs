using System.Diagnostics;
using System.Text.Json;
using BiliDesk.Services;

namespace BiliDesk.Mac;

internal static class MacWebLogin
{
    public static async Task<bool> OpenAsync(bool fresh = false)
    {
        string helper = Path.Combine(AppContext.BaseDirectory,"BiliDeskPlayer"); if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
        if (!File.Exists(helper)) throw new FileNotFoundException("请先构建原生登录组件",helper);
        string directory = Path.Combine(AppPaths.DataDir,"login-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory,UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            string input = Path.Combine(directory,"request.json"), output = Path.Combine(directory,"session.json");
            var seed = (fresh ? "" : SessionManager.Instance.BuildCookieHeader()).Split(';',StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().Split('=',2)).Where(x => x.Length == 2).ToDictionary(x => x[0],x => x[1]);
            File.WriteAllText(input,JsonSerializer.Serialize(new { outputPath = output,cookies = seed })); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(input,UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var info = new ProcessStartInfo(helper) { UseShellExecute = false }; info.ArgumentList.Add("--web-login"); info.ArgumentList.Add(input);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("网页登录组件启动失败"); await process.WaitForExitAsync();
            if (process.ExitCode != 0 || !File.Exists(output)) return false;
            var cookies = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(output)) ?? [];
            if (!cookies.TryGetValue("SESSDATA",out var session) || string.IsNullOrEmpty(session) || !cookies.TryGetValue("bili_jct",out var csrf) || string.IsNullOrEmpty(csrf)) throw new InvalidDataException("网页登录未返回完整会话");
            if (!cookies.TryGetValue("DedeUserID", out var id) || !long.TryParse(id, out var mid) || mid <= 0)
                throw new InvalidDataException("网页登录未返回账号 ID");
            SessionManager.Instance.UpdateFromCookies(cookies); return true;
        }
        finally { try { Directory.Delete(directory,true); } catch { } }
    }
}
