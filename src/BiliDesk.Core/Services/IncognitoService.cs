namespace BiliDesk.Services;

public sealed class IncognitoService
{
    public static IncognitoService Instance { get; } = new();
    private IncognitoService() { }

    private volatile bool _active;
    public bool IsActive => _active;
    public bool IsPermanent { get; private set; }
    public event Action? Changed;

    public void InitializeFromSettings()
    {
        var permanent = SettingsStore.Instance.IncognitoPermanent;
        Set(permanent, permanent);
    }

    public void Set(bool active, bool permanent)
    {
        permanent &= active;
        var changed = active != _active || permanent != IsPermanent;
        _active = active;
        IsPermanent = permanent;
        var settings = SettingsStore.Instance;
        if (settings.IncognitoPermanent != permanent)
        {
            settings.IncognitoPermanent = permanent;
            settings.Save();
        }
        if (changed) Changed?.Invoke();
    }
}
