using SegmentPractice;
using System.Text.Json;

foreach (var (text, expected) in new[] { ("01:20", 80d), ("00:35.250", 35.25d), ("80.5", 80.5d), ("0", 0d) })
    Require(SegmentRange.TryParseTime(text, out var actual) && Math.Abs(actual - expected) < 0.00001, "time parse " + text);
foreach (var text in new[] { "-1", "NaN", "Infinity", "1:60", "1:-2", "a:b", "01:02:03" })
    Require(!SegmentRange.TryParseTime(text, out _), "must reject invalid time " + text);
Console.WriteLine("PASS seconds and mm:ss input, malformed and nonfinite times");

var range = new SegmentRange { StartSeconds = 80, EndSeconds = 95, LeadInSeconds = 2 };
Require(range.Validate(120, out _) && range.PlaybackStart == 78, "lead-in must precede the requested segment");
range.StartSeconds = 0.5;
Require(range.PlaybackStart == 0, "lead-in must not seek before the audio");
range.EndSeconds = 120;
Require(!range.Validate(120, out _), "segment must end before the normal result transition");
range.EndSeconds = 1;
Require(!range.Validate(120, out _), "reject segments shorter than one second");
range.EndSeconds = double.NaN;
Require(!range.Validate(120, out _), "reject corrupt range settings");
Console.WriteLine("PASS lead-in, audio bounds, minimum duration, corrupt range validation");

var settings = new PracticeSettings();
settings.Charts["72-2:2"] = new() { StartSeconds = 20, EndSeconds = 35 };
settings.Charts["72-2:3"] = new() { StartSeconds = 80, EndSeconds = 95 };
var restored = JsonSerializer.Deserialize<PracticeSettings>(JsonSerializer.Serialize(settings))!;
Require(restored.Charts["72-2:2"].StartSeconds == 20 && restored.Charts["72-2:3"].StartSeconds == 80, "ranges must be separate for each chart difficulty");
Console.WriteLine("PASS settings preserve per-song and per-difficulty ranges");

var plan = SeekPlan.Create(18, 0, 10_000_000, 100);
Require(plan.StopwatchTicks == 180_000_000 && plan.TimerTick == 1800 && plan.LastMusicMilliseconds == 18000, "master clock, 100 Hz note timers, and millisecond cache must seek to the same time");
var delayed = SeekPlan.Create(18, 0.805, 10_000_000, 100);
Require(Math.Abs(delayed.GameSeconds - 18.805) < 0.0001 && delayed.AudioSeconds == 18 && delayed.StopwatchTicks == 188_050_000, "preserve charts whose game timer starts before their audio");
Console.WriteLine("PASS master stopwatch seek, centisecond timer precision, millisecond cache, chart audio offset");

var loop = PlaybackRequest.ForLoop(new() { StartSeconds = 80, EndSeconds = 95, LeadInSeconds = 0 }, 120);
Require(loop.PlaybackStart == 80 && !loop.ReachedSegmentEnd(94.99) && loop.ReachedSegmentEnd(95), "zero lead-in and exact loop endpoint");
var jump = PlaybackRequest.ForJump(80, 120);
Require(jump.PlaybackStart == 80 && jump.EndSeconds == null && !jump.ReachedSegmentEnd(95) && !jump.ReachedSegmentEnd(120), "a jump must keep playing past the old loop endpoint");
Require(PlaybackRequest.ForJump(0, 120).PlaybackStart == 0, "jumping backwards to the start must be allowed");
foreach (var invalid in new[] { -1d, 120, double.NaN, double.PositiveInfinity })
{
    var rejected = false;
    try { PlaybackRequest.ForJump(invalid, 120); } catch (ArgumentException) { rejected = true; }
    Require(rejected, "reject invalid jump point " + invalid);
}
var legacy = JsonSerializer.Deserialize<PracticeSettings>("{\"Charts\":{}}")!;
Require(legacy.SkipOpening, "existing settings must get the new intro skip default without losing chart ranges");
Console.WriteLine("PASS arbitrary jump, backward jump, loop/jump separation, zero lead-in, intro preference migration");

static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
