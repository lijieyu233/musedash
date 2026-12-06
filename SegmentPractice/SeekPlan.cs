namespace SegmentPractice;

internal readonly record struct SeekPlan(double AudioSeconds, double GameSeconds, long StopwatchTicks, int TimerTick, float LastMusicMilliseconds)
{
    internal static SeekPlan Create(double audioSeconds, double gameAudioOffset, long stopwatchFrequency, int timerPrecision)
    {
        if (!double.IsFinite(audioSeconds) || audioSeconds < 0 || !double.IsFinite(gameAudioOffset) || stopwatchFrequency <= 0 || timerPrecision <= 0)
            throw new ArgumentOutOfRangeException(nameof(audioSeconds));
        var gameSeconds = Math.Max(0, audioSeconds + gameAudioOffset);
        return new(audioSeconds, gameSeconds, checked((long)Math.Round(gameSeconds * stopwatchFrequency)),
            checked((int)Math.Round(gameSeconds * timerPrecision)), (float)(gameSeconds * 1000d));
    }
}
