using BetterSort.Data;
using BetterSort.Sort;
using BetterSort.Sort.Comparers;

var fixtureRoot = Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../")), "fixtures", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixtureRoot);
var logPath = Path.Combine(fixtureRoot, "session.log");
File.WriteAllText(logPath, "with data: [{\"music_uid\":\"test-song\",\"music_difficulty\":2,\"result_finished\":true,\"result_acc\":94.2,\"result_score\":12345,\"result_combo\":55,\"result_full_combo\":false}]\n");
var records = LogScoreParser.ScanLogDirectory(fixtureRoot, new(), DateTime.MinValue, out var watermark);
Require(records.TryGetValue("test-song-1", out var record) && Math.Abs(record.BestAccuracy!.Value - 94.2f) < 0.001f, "first full scan must parse the played chart");
Require(watermark > DateTime.MinValue, "successful full scan must advance the watermark");
Require(MelonLogger.Warnings.Count == 0, "full scan must not swallow DateTime overflow");
Console.WriteLine("PASS first full scan reads scores without DateTime underflow");

File.AppendAllText(logPath, "with data: {\"music_uid\":\"test-song\",\"music_difficulty\":2,\"result_finished\":true,\"result_acc\":97.5,\"result_score\":12400}\n");
records = LogScoreParser.ScanLogDirectory(fixtureRoot, records, watermark, out _);
Require(records["test-song-1"].BestAccuracy == 97.5f, "incremental scan must read newly appended scores within its overlap window");
Console.WriteLine("PASS incremental scan updates the best accuracy");

var songs = new List<SongInfo>
{
    new() { Uid = "unplayed-a" },
    new() { Uid = "high", BestAccuracy = 99.1f },
    new() { Uid = "zero", BestAccuracy = 0f },
    new() { Uid = "low", BestAccuracy = 87.3f },
    new() { Uid = "unplayed-b" },
    new() { Uid = "tie-b", BestAccuracy = 95f },
    new() { Uid = "tie-a", BestAccuracy = 95f }
};
songs.Sort(new AchievementComparer(true));
Require(songs.Take(5).Select(s => s.Uid).SequenceEqual(new[] { "zero", "low", "tie-a", "tie-b", "high" }), "ascending must sort all played charts before unplayed charts, including 0% records");
Require(songs.Skip(5).All(s => !s.HasAccuracy), "unplayed charts must remain at the end");
songs.Sort(new AchievementComparer(false));
Require(songs.Take(5).Select(s => s.Uid).SequenceEqual(new[] { "high", "tie-a", "tie-b", "low", "zero" }), "descending must reverse only accuracy and preserve the unplayed tail");
Console.WriteLine("PASS ascending and descending keep unplayed charts last and ties stable");

BetterSort.UI.SortListStart.Request();
UnityEngine.Time.unscaledTime = 30f;
BetterSort.UI.SortListStart.Tick();
Require(BetterSort.UI.StageVisibility.Stage.Calls == 0, "menu visibility must not trigger song navigation");
BetterSort.UI.StageVisibility.IsSongListVisible = true;
BetterSort.UI.SortListStart.Tick();
UnityEngine.Time.unscaledTime = 30.4f;
BetterSort.UI.SortListStart.Tick();
Require(BetterSort.UI.StageVisibility.Stage.Selected == 0 && BetterSort.UI.StageVisibility.Stage.musicFancyScrollView.Target == 0, "sort must show its first result even after waiting in the main menu");
BetterSort.UI.SortListStart.Tick();
Require(BetterSort.UI.StageVisibility.Stage.Calls == 1, "sort navigation must not keep overriding the user's selection");
Console.WriteLine("PASS accuracy sorting moves to the first result once the list becomes visible");

BetterSort.SettingManager.SortMode = SortMode.Default;
BetterSort.UI.SortListStart.Request();
UnityEngine.Time.unscaledTime = 32f;
BetterSort.UI.SortListStart.Tick();
Require(BetterSort.UI.StageVisibility.Stage.Calls == 1, "default order must not force navigation");
Console.WriteLine("PASS default ordering preserves the selected song");

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
