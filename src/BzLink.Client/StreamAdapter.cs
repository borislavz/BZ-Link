using BzLink.Protocol;

namespace BzLink.Client;

/// <summary>
/// Observe-only adaptive encode budgets. Good/Better/Best are ceilings; working
/// knobs step down bitrate → width → fps within VP8 when Master Mbps / send
/// backpressure show the path cannot hold the target. No connect probe (Tailscale noise).
/// </summary>
internal sealed class StreamAdapter
{
    private static readonly int[] WidthLadder = [1920, 1600, 1280, 1024, 960];

    private QualityProfile _ceiling;
    private QualityProfile _floor;
    private QualityProfile _working;
    private double _masterMbps;
    private int _masterDropped;
    private int _sendOk;
    private int _sendDrop;
    private int _distressStreak;
    private int _healthyStreak;
    private long _lastEvalTick;
    private bool _dirtyStatus = true;

    public StreamAdapter(QualityProfile ceiling)
    {
        ResetCeiling(ceiling);
    }

    public QualityProfile Ceiling => _ceiling;
    public QualityProfile Working => _working;
    public bool IsAdaptedDown =>
        _working.Codec != _ceiling.Codec ||
        _working.BitRate < _ceiling.BitRate ||
        _working.MaxWidth < _ceiling.MaxWidth ||
        _working.Fps < _ceiling.Fps ||
        _working.JpegQuality < _ceiling.JpegQuality;

    public void ResetCeiling(QualityProfile ceiling)
    {
        _ceiling = ceiling;
        _floor = QualityProfile.Floor(ceiling.Quality, ceiling.Codec);
        // Start at ceiling; step down only when observe shows distress.
        _working = ceiling;
        _distressStreak = 0;
        _healthyStreak = 0;
        _sendOk = 0;
        _sendDrop = 0;
        _masterDropped = 0;
        _dirtyStatus = true;
        _lastEvalTick = 0;
    }

    public void NoteSendOk() => Interlocked.Increment(ref _sendOk);

    public void NoteSendDrop() => Interlocked.Increment(ref _sendDrop);

    public void NoteMasterStats(float mbps, ushort droppedFrames)
    {
        _masterMbps = mbps;
        Interlocked.Add(ref _masterDropped, droppedFrames);
    }

    public bool TryConsumeStatus(out AdaptStatusMessage status)
    {
        if (!_dirtyStatus)
        {
            status = default;
            return false;
        }

        _dirtyStatus = false;
        status = new AdaptStatusMessage(
            _ceiling.Quality,
            _working.Codec,
            _working.MaxWidth,
            _working.BitRate,
            _working.Fps,
            _working.JpegQuality,
            IsAdaptedDown);
        return true;
    }

    public AdaptStatusMessage CurrentStatus() =>
        new(
            _ceiling.Quality,
            _working.Codec,
            _working.MaxWidth,
            _working.BitRate,
            _working.Fps,
            _working.JpegQuality,
            IsAdaptedDown);

    /// <summary>Evaluate ~every 1.5s. Returns true when working profile should change.</summary>
    public bool TryEvaluate(out QualityProfile next, out string reason)
    {
        next = _working;
        reason = "";
        var now = Environment.TickCount64;
        if (_lastEvalTick != 0 && now - _lastEvalTick < 1500)
            return false;
        _lastEvalTick = now;

        var sendOk = Interlocked.Exchange(ref _sendOk, 0);
        var sendDrop = Interlocked.Exchange(ref _sendDrop, 0);
        var masterDropped = Interlocked.Exchange(ref _masterDropped, 0);

        var targetMb = _working.BitRate / 1_000_000.0;
        // Low Mbps alone is normal on a static desktop (unchanged-frame skips).
        // Treat the path as thin only when we are actively pushing frames and Master
        // still reports far below the encode budget, or when drops are observed.
        var pushingHard = sendOk >= Math.Max(2, _working.Fps / 2);
        var pathThin = pushingHard && _masterMbps > 0.05 && targetMb > 0.2 &&
                       _masterMbps < targetMb * 0.55;
        var distressed = sendDrop > 0 || masterDropped > 0 || pathThin;
        var healthy = !distressed && sendOk > 0;

        if (distressed)
        {
            _distressStreak++;
            _healthyStreak = 0;
        }
        else if (healthy)
        {
            _healthyStreak++;
            _distressStreak = 0;
        }
        else
        {
            _distressStreak = Math.Max(0, _distressStreak - 1);
            _healthyStreak = Math.Max(0, _healthyStreak - 1);
        }

        if (_distressStreak >= 2)
        {
            _distressStreak = 0;
            if (TryStepDown(out next, out reason))
            {
                _working = next;
                _dirtyStatus = true;
                return true;
            }
        }

        if (_healthyStreak >= 4)
        {
            _healthyStreak = 0;
            if (TryStepUp(out next, out reason))
            {
                _working = next;
                _dirtyStatus = true;
                return true;
            }
        }

        return false;
    }

    private bool TryStepDown(out QualityProfile next, out string reason)
    {
        next = _working;
        reason = "";

        // Stay on VP8: bitrate → width → fps. JPEG only when VP8 floor still distressed.
        if (_working.Codec != ScreenCodec.Jpeg)
        {
            if (_working.BitRate > _floor.BitRate)
            {
                var stepped = StepBitRateDown(_working.BitRate, _floor.BitRate);
                next = _working with { BitRate = stepped };
                reason = $"bitrate {_working.BitRate / 1_000_000.0:0.##}→{stepped / 1_000_000.0:0.##} Mb";
                return true;
            }

            if (_working.MaxWidth > _floor.MaxWidth)
            {
                var w = StepWidthDown(_working.MaxWidth, _floor.MaxWidth);
                next = _working with { MaxWidth = w };
                reason = $"width {_working.MaxWidth}→{w}";
                return true;
            }

            if (_working.Fps > _floor.Fps)
            {
                var fps = Math.Max(_floor.Fps, _working.Fps - 2);
                next = _working with { Fps = fps };
                reason = $"fps {_working.Fps}→{fps}";
                return true;
            }

            // Path too thin for VP8 floor → thin JPEG.
            next = _floor with
            {
                Codec = ScreenCodec.Jpeg,
                BitRate = Math.Min(_floor.BitRate, 1_000_000),
                MaxWidth = Math.Min(_floor.MaxWidth, 1280),
                Fps = Math.Min(_floor.Fps, 6),
                JpegQuality = Math.Min(_floor.JpegQuality, 45),
            };
            reason = "VP8 floor still distressed → JPEG";
            return true;
        }

        // JPEG budget shed (Android / thin-path fallback).
        if (_working.JpegQuality > _floor.JpegQuality)
        {
            var q = Math.Max(_floor.JpegQuality, _working.JpegQuality - 8);
            next = _working with { JpegQuality = q };
            reason = $"jpeg q {_working.JpegQuality}→{q}";
            return true;
        }

        if (_working.MaxWidth > _floor.MaxWidth)
        {
            var w = StepWidthDown(_working.MaxWidth, _floor.MaxWidth);
            next = _working with { MaxWidth = w };
            reason = $"jpeg width {_working.MaxWidth}→{w}";
            return true;
        }

        if (_working.Fps > _floor.Fps)
        {
            var fps = Math.Max(_floor.Fps, _working.Fps - 2);
            next = _working with { Fps = fps };
            reason = $"jpeg fps {_working.Fps}→{fps}";
            return true;
        }

        return false;
    }

    private bool TryStepUp(out QualityProfile next, out string reason)
    {
        next = _working;
        reason = "";

        // Recover toward ceiling: bitrate → width → fps (restore clarity before motion).
        // Do not auto-pick VP9/AV1. From JPEG, return to VP8 only when ceiling is VP8.
        if (_working.Codec == ScreenCodec.Jpeg && _ceiling.Codec != ScreenCodec.Jpeg)
        {
            next = _floor with { Codec = _ceiling.Codec };
            reason = $"JPEG → {_ceiling.Codec} at floor";
            return true;
        }

        if (_working.BitRate < _ceiling.BitRate)
        {
            var stepped = StepBitRateUp(_working.BitRate, _ceiling.BitRate);
            next = _working with { BitRate = stepped };
            reason = $"bitrate {_working.BitRate / 1_000_000.0:0.##}→{stepped / 1_000_000.0:0.##} Mb";
            return true;
        }

        if (_working.MaxWidth < _ceiling.MaxWidth)
        {
            var w = StepWidthUp(_working.MaxWidth, _ceiling.MaxWidth);
            next = _working with { MaxWidth = w };
            reason = $"width {_working.MaxWidth}→{w}";
            return true;
        }

        if (_working.Fps < _ceiling.Fps)
        {
            var fps = Math.Min(_ceiling.Fps, _working.Fps + 2);
            next = _working with { Fps = fps };
            reason = $"fps {_working.Fps}→{fps}";
            return true;
        }

        if (_working.Codec == ScreenCodec.Jpeg && _working.JpegQuality < _ceiling.JpegQuality)
        {
            var q = Math.Min(_ceiling.JpegQuality, _working.JpegQuality + 5);
            next = _working with { JpegQuality = q };
            reason = $"jpeg q {_working.JpegQuality}→{q}";
            return true;
        }

        return false;
    }

    private static long StepBitRateDown(long current, long floor)
    {
        var next = (long)(current * 0.66);
        // Snap to round Mbps-ish values for stable encoder recreates.
        next = Math.Max(floor, (next / 100_000) * 100_000);
        if (next >= current)
            next = Math.Max(floor, current - 200_000);
        return next;
    }

    private static long StepBitRateUp(long current, long ceiling)
    {
        var next = (long)(current * 1.35);
        next = Math.Min(ceiling, ((next + 99_999) / 100_000) * 100_000);
        if (next <= current)
            next = Math.Min(ceiling, current + 300_000);
        return next;
    }

    private static int StepWidthDown(int current, int floor)
    {
        foreach (var w in WidthLadder)
        {
            if (w < current && w >= floor)
                return w;
        }

        return floor;
    }

    private static int StepWidthUp(int current, int ceiling)
    {
        for (var i = WidthLadder.Length - 1; i >= 0; i--)
        {
            var w = WidthLadder[i];
            if (w > current && w <= ceiling)
                return w;
        }

        return ceiling;
    }
}
