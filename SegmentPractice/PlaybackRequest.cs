namespace SegmentPractice;

internal enum PlaybackMode { Loop, Jump }

internal sealed record PlaybackRequest(PlaybackMode Mode, double StartSeconds, double? EndSeconds, double LeadInSeconds, bool? ResumeAfterSeek = null)
{
    public double PlaybackStart => Math.Max(0, StartSeconds - LeadInSeconds);
    public bool ReachedSegmentEnd(double audioSeconds) => Mode == PlaybackMode.Loop && EndSeconds.HasValue && audioSeconds >= EndSeconds.Value;

    public static PlaybackRequest ForLoop(SegmentRange range, double duration)
    {
        if (!range.Validate(duration, out var error)) throw new ArgumentException(error);
        return new(PlaybackMode.Loop, range.StartSeconds, range.EndSeconds, range.LeadInSeconds, true);
    }

    public static PlaybackRequest ForJump(double seconds, double duration, bool resumeAfterSeek = false)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || !double.IsFinite(duration) || duration <= 0 || seconds > duration - 0.5)
            throw new ArgumentException("跳转时间须在歌曲开始与结束前 0.5 秒之间");
        return new(PlaybackMode.Jump, seconds, null, 0, resumeAfterSeek);
    }
}
