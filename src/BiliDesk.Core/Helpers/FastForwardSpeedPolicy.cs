namespace BiliDesk.Helpers;

public static class FastForwardSpeedPolicy
{
    public const float Default = 2f;
    public static IReadOnlyList<float> Presets { get; } = Array.AsReadOnly(new[] { 1.5f, Default, 3f });
    public static bool IsPreset(float value) => Presets.Contains(value);
    public static float Normalize(float value) => IsPreset(value) ? value : Default;
    public static string LabelOf(float value) => Normalize(value) switch
    {
        1.5f => "1.5×",
        3f => "3.0×",
        _ => "2.0×"
    };
}
