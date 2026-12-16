using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record Account(long Mid, string Name = "", string Face = "");

public partial class SessionManager
{
    private readonly object accountLock = new();
    private static string IndexPath => Path.Combine(AppPaths.DataDir, "accounts.json");
    private static string AccountPath(long mid) => Path.Combine(AppPaths.DataDir, "accounts", $"{mid}.json");
    public long CurrentMid => HasLogin && long.TryParse(Current.DedeUserID, out var id) ? id : 0;

    public IReadOnlyList<Account> Accounts
    {
        get
        {
            lock (accountLock)
            {
                try
                {
                    if (File.Exists(IndexPath))
                        return JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(IndexPath)) ?? new();
                }
                catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
                return Array.Empty<Account>();
            }
        }
    }

    private void Store(Account account, Session session)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(AccountPath(account.Mid))!);
        PrivateFile.WriteAllText(AccountPath(account.Mid), JsonSerializer.Serialize(session, JsonOpts));
        var list = Accounts.ToList();
        int i = list.FindIndex(x => x.Mid == account.Mid);
        if (i < 0) list.Add(account);
        else if (list[i] == account) return;
        else list[i] = account;
        PrivateFile.WriteAllText(IndexPath, JsonSerializer.Serialize(list, JsonOpts));
    }

    public void AddOrUpdateCurrentAccount()
    {
        lock (accountLock)
        {
            if (!_loaded || CurrentMid <= 0) return;
            try { Store(Accounts.FirstOrDefault(x => x.Mid == CurrentMid) ?? new(CurrentMid), Current); }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
        }
    }

    public void UpdateProfile(UserState profile)
    {
        lock (accountLock)
        {
            if (!HasLogin || !profile.IsLogin || profile.Mid <= 0) return;
            if (CurrentMid == 0)
            {
                Current.DedeUserID = profile.Mid.ToString();
                Save();
            }
            if (CurrentMid != profile.Mid) return;
            try { Store(new(profile.Mid, profile.Name, profile.Face), Current); }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
        }
    }

    private Session ReadAccount(long mid)
    {
        var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(AccountPath(mid)));
        if (mid <= 0 || string.IsNullOrEmpty(s?.SessData) || s.DedeUserID != mid.ToString())
            throw new InvalidDataException("账号凭据无效");
        return s;
    }

    public async Task<Account?> RefreshProfileAsync(ApiClient api, long mid)
    {
        Session snapshot;
        try { snapshot = ReadAccount(mid); }
        catch { return null; }
        var account = await api.GetNavProfileAsync(mid, BuildCookieHeader(snapshot));
        lock (accountLock)
        {
            if (account == null || Accounts.All(a => a.Mid != mid)) return null;
            Session latest;
            try { latest = ReadAccount(mid); }
            catch { return null; }
            if (latest.SessData != snapshot.SessData) return null;
            Store(account, latest);
            return account;
        }
    }

    public void SwitchTo(long mid)
    {
        lock (accountLock)
        {
            if (!_loaded && !_diskUnreadable) Load();
            var next = ReadAccount(mid);
            ParkUnreadable();
            PrivateFile.WriteAllText(FilePath, JsonSerializer.Serialize(next, JsonOpts));
            Current = next;
            FingerprintResetRequested?.Invoke();
        }
        Changed?.Invoke();
    }

    public void RemoveAccount(long mid)
    {
        if (mid <= 0) return;
        if (mid == CurrentMid) Clear();
        else Forget(mid);
    }

    private void Forget(long mid)
    {
        if (mid <= 0) return;
        lock (accountLock)
        {
            var path = AccountPath(mid);
            if (File.Exists(path)) File.Delete(path);
            PrivateFile.WriteAllText(IndexPath, JsonSerializer.Serialize(Accounts.Where(a => a.Mid != mid), JsonOpts));
        }
    }
}
