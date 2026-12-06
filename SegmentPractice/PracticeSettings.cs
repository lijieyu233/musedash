using System.Globalization;

namespace SegmentPractice;

internal sealed class PracticeSettings
{
    public Dictionary<string, SegmentRange> Charts { get; set; } = new();
    public bool SkipOpening { get; set; } = true;
}

internal sealed class SegmentRange
{
    public double StartSeconds { get; set; } = 20;
    public double EndSeconds { get; set; } = 35;
    public double LeadInSeconds { get; set; } = 2;

    public double PlaybackStart => Math.Max(0, StartSeconds - LeadInSeconds);

    public bool Validate(double duration, out string error)
    {
        if (!double.IsFinite(StartSeconds) || !double.IsFinite(EndSeconds) || !double.IsFinite(LeadInSeconds))
            error = "时间必须是有效数字";
        else if (StartSeconds < 0 || EndSeconds <= StartSeconds || EndSeconds - StartSeconds < 1)
            error = "终点至少比起点晚 1 秒";
        else if (LeadInSeconds < 0 || LeadInSeconds > 10)
            error = "准备时间须在 0～10 秒之间";
        else if (duration > 0 && EndSeconds > duration - 0.5)
            error = "终点需在歌曲结束前至少 0.5 秒";
        else { error = ""; return true; }
        return false;
    }

    public static bool TryParseTime(string input, out double value)
    {
        value = 0;
        var parts = input.Trim().Split(':');
        if (parts.Length == 1) return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value) && value >= 0;
        if (parts.Length != 2 || !int.TryParse(parts[0], out var minutes) || minutes < 0 ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds < 0 || seconds >= 60) return false;
        value = minutes * 60d + seconds;
        return true;
    }

    public static string Format(double time) => $"{(int)Math.Max(0, time) / 60:00}:{Math.Max(0, time) % 60:00.000}";
}
