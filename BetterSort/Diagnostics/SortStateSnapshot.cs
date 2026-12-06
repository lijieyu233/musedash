using System.Text.Json;
using BetterSort.Patches;
using BetterSort.Sort;
using BetterSort.UI;
using Il2Cpp;
using UnityEngine;

namespace BetterSort.Diagnostics;

// A local snapshot of the actual game list and viewport, independent of hook messages.
internal static class SortStateSnapshot
{
    private static float _nextCheck;
    private static string? _lastSignature;

    internal static void Tick()
    {
        if (Time.unscaledTime < _nextCheck || !StageVisibility.IsSongListVisible) return;
        _nextCheck = Time.unscaledTime + 1f;
        try
        {
            var dbm = MusicTagManager.instance?.m_DbMusicTag;
            var uids = dbm?.m_StageShowMusicUids;
            var all = dbm?.m_AllMusicInfo;
            var fsv = StageVisibility.Stage?.musicFancyScrollView;
            if (dbm == null || uids == null || all == null || fsv == null) return;
            var signature = $"{SortPatch.ListVersion}:{uids.Count}:{fsv.selectItemIndex}:{SettingManager.SortMode}:{SettingManager.SortAscending}";
            if (signature == _lastSignature) return;
            SortPatch.GetLevelRange(dbm, out var lo, out var hi);
            var rows = new List<object>();
            var played = 0;
            var violations = 0;
            var unplayedSeen = false;
            float? previous = null;
            for (var i = 0; i < uids.Count; i++)
            {
                var uid = uids[i];
                if (string.IsNullOrEmpty(uid) || !all.TryGetValue(uid, out var info) || info == null || SortPatch.IsRandomSongCached(info, uid)) continue;
                var song = SortPatch.BuildSongInfo(uid, info, lo, hi);
                if (song.BestAccuracy is { } accuracy)
                {
                    played++;
                    if (unplayedSeen) violations++;
                    if (previous is { } p && (SettingManager.SortAscending ? accuracy < p : accuracy > p)) violations++;
                    previous = accuracy;
                }
                else unplayedSeen = true;
                rows.Add(new
                {
                    index = i, song.Uid, song.Name, bucket = (int)song.Bucket,
                    song.Level, song.BestAccuracy, song.BestScore,
                    levels = new[] { info.callBackDifficulty1, info.callBackDifficulty2, info.callBackDifficulty3, info.callBackDifficulty4, info.callBackDifficulty5 },
                    chartAccuracies = Enumerable.Range(0, 5).Select(b => Data.ScoreRepository.GetBest(uid, (DifficultyBucket)b).BestAccuracy).ToArray()
                });
            }
            var selected = dbm.m_CurSelectedMusicInfo;
            var snapshot = new
            {
                capturedUtc = DateTime.UtcNow, version = MelonBuildInfo.ModVersion,
                mode = SettingManager.SortMode.ToString(), ascending = SettingManager.SortAscending,
                levelRange = new[] { lo, hi }, played, total = rows.Count,
                accuracyOrderViolations = violations,
                selectedIndex = fsv.selectItemIndex, scrollPosition = fsv.currentScrollPosition,
                selectedUid = selected?.uid, selectedName = selected?.name, rows
            };
            Directory.CreateDirectory(Data.ScoreRepository.CacheDir);
            File.WriteAllText(Path.Combine(Data.ScoreRepository.CacheDir, "sort-state.json"), JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            _lastSignature = signature;
            MelonLogger.Msg($"[BetterSort] 实际列表核对:有成绩={played}/{rows.Count},准确度顺序异常={violations},选中索引={fsv.selectItemIndex},滚动位置={fsv.currentScrollPosition:F1}");
        }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] 排序快照失败:{ex.Message}"); }
    }
}
