namespace BzLink.Protocol;

/// <summary>Master-selected stream quality preset (codec + encode budgets chosen automatically).</summary>
public enum StreamQuality : byte
{
    Good = 0,
    Better = 1,
    Best = 2,
}

/// <summary>Concrete encode knobs derived from <see cref="StreamQuality"/>.</summary>
public readonly record struct QualityProfile(
    StreamQuality Quality,
    ScreenCodec Codec,
    int MaxWidth,
    long BitRate,
    int CpuUsed,
    int Fps,
    int JpegQuality)
{
    /// <summary>
    /// VP8-first LAN budgets. Best ≈ LAN trial (VP8, ~1920, ~6 Mbps, cpu-used 5, 15 fps).
    /// Good / Better step those levers down. Codec can be overridden (e.g. Android JPEG-only decode).
    /// </summary>
    public static QualityProfile For(StreamQuality quality, ScreenCodec? codecOverride = null)
    {
        var q = Normalize(quality);
        var profile = q switch
        {
            StreamQuality.Best => new QualityProfile(
                StreamQuality.Best,
                ScreenCodec.Vp8,
                MaxWidth: 1920,
                BitRate: 6_000_000,
                CpuUsed: 5,
                Fps: 15,
                JpegQuality: 85),
            StreamQuality.Better => new QualityProfile(
                StreamQuality.Better,
                ScreenCodec.Vp8,
                MaxWidth: 1600,
                BitRate: 3_000_000,
                CpuUsed: 6,
                Fps: 12,
                JpegQuality: 70),
            _ => new QualityProfile(
                StreamQuality.Good,
                ScreenCodec.Vp8,
                MaxWidth: 1280,
                BitRate: 1_500_000,
                CpuUsed: 8,
                Fps: 8,
                JpegQuality: 55),
        };

        if (codecOverride is null)
            return profile;

        var codec = codecOverride.Value is ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1
            ? codecOverride.Value
            : ScreenCodec.Vp8;
        return profile with { Codec = codec };
    }

    public static StreamQuality Normalize(StreamQuality value) =>
        value is StreamQuality.Good or StreamQuality.Better or StreamQuality.Best
            ? value
            : StreamQuality.Better;

    public string DisplayName => Quality switch
    {
        StreamQuality.Best => "Best",
        StreamQuality.Better => "Better",
        _ => "Good",
    };

    /// <summary>
    /// Lowest encode budget that still meets this quality floor.
    /// Adaptation may step between <see cref="For"/> (ceiling) and this floor; below the
    /// floor VP8 may fall back to thin JPEG only when the path cannot hold VP8.
    /// </summary>
    public static QualityProfile Floor(StreamQuality quality, ScreenCodec? codecOverride = null)
    {
        var q = Normalize(quality);
        var profile = q switch
        {
            StreamQuality.Best => new QualityProfile(
                StreamQuality.Best,
                ScreenCodec.Vp8,
                MaxWidth: 1280,
                BitRate: 1_500_000,
                CpuUsed: 6,
                Fps: 8,
                JpegQuality: 55),
            StreamQuality.Better => new QualityProfile(
                StreamQuality.Better,
                ScreenCodec.Vp8,
                MaxWidth: 1280,
                BitRate: 1_200_000,
                CpuUsed: 7,
                Fps: 6,
                JpegQuality: 50),
            _ => new QualityProfile(
                StreamQuality.Good,
                ScreenCodec.Vp8,
                MaxWidth: 960,
                BitRate: 800_000,
                CpuUsed: 8,
                Fps: 4,
                JpegQuality: 40),
        };

        if (codecOverride is null)
            return profile;

        var codec = codecOverride.Value is ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1
            ? codecOverride.Value
            : ScreenCodec.Vp8;
        return profile with { Codec = codec };
    }
}
