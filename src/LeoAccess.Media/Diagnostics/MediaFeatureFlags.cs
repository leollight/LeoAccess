namespace LeoAccess.Media.Diagnostics;

/// <summary>
/// Runtime switches for media changes. Defaults are the optimized paths; set the
/// environment variable to "0" to fall back to the previous implementation.
/// </summary>
public static class MediaFeatureFlags
{
    public static bool CursorRegionComposite { get; } =
        IsEnabled("LEOACCESS_MEDIA_CURSOR_REGION", defaultValue: true);

    public static bool RenderBgra32 { get; } =
        IsEnabled("LEOACCESS_MEDIA_RENDER_BGRA32", defaultValue: true);

    /// <summary>Legacy behavior: tear down the codec on every keyframe.</summary>
    public static bool Vp8ResetOnEveryKeyFrame { get; } =
        IsEnabled("LEOACCESS_MEDIA_VP8_RESET_KEYFRAMES", defaultValue: false);

    private static bool IsEnabled(string name, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;
        return value is not ("0" or "false" or "False" or "off" or "OFF");
    }
}
