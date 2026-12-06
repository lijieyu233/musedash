using BetterSort.Sort;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterSort.Data;

/// <summary>
/// musedash.moe 排行榜数据:玩家在某 (packUid, bucket) 上的全球位次。
/// <para>
/// 用户原话:"排行榜和名次是官方的分数排行榜……这个可以参考 moe 的排行榜"——
/// 即 muse dash 官方的 PeroPero 服务器返回的榜单由 musedash.moe 镜像,
/// 我们直接读 musedash.moe 的 API 即可。
/// </para>
/// <para>
/// v0.2 阶段只暴露查询接口(返回 null),v0.4 实测 API schema 后再补解析。
/// </para>
/// </summary>
internal static class LeaderboardRepository
{
    private static readonly Dictionary<string, LeaderboardCacheEntry> _cache = new();

    private static string CacheDir =>
        Path.Combine(MelonEnvironment.UserDataDirectory, "BetterSort");

    public sealed class LeaderboardCacheEntry
    {
        [JsonPropertyName("player_id")]
        public string PlayerId { get; set; } = string.Empty;

        [JsonPropertyName("rank")]
        public int Rank { get; set; }

        [JsonPropertyName("score")]
        public int Score { get; set; }

        [JsonPropertyName("accuracy")]
        public float Accuracy { get; set; }

        [JsonPropertyName("fetched_at")]
        public DateTime FetchedAt { get; set; }
    }

    public static void Load()
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var path = Path.Combine(CacheDir, "leaderboard.json");
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path, Encoding.UTF8);
            var data = JsonSerializer.Deserialize<Dictionary<string, LeaderboardCacheEntry>>(json);
            if (data is null) return;
            foreach (var (k, v) in data) _cache[k] = v;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] LeaderboardRepository 加载缓存失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 给定 (musicUid, bucket) 返回玩家全球位次。null = 未知 / 未上榜。
    /// 榜单是"曲目+难度"粒度,必须按曲目 UID 键;旧版按曲包 UID 键会让
    /// 同一曲包的所有歌共享一个名次。
    /// </summary>
    public static LeaderboardCacheEntry? GetRank(string musicUid, DifficultyBucket bucket)
    {
        var key = $"{musicUid}-{(int)bucket}";
        return _cache.TryGetValue(key, out var v) ? v : null;
    }

    /// <summary>
    /// 从游戏运行时排名缓存(<see cref="RuntimeRankSource"/>,官方服务器数据的内存投影)
    /// 合并进位次缓存。只改内存,不落盘——排名随全局变动,每次进选曲重新收集。
    /// <para>返回是否有条目新增或名次前进(v0.6.28:调用方据此决定是否失效
    /// SongInfo 构建缓存,无变化的合并不触发全曲库重建)。</para>
    /// </summary>
    public static bool ImportFromRuntime()
    {
        try
        {
            if (!RuntimeRankSource.TryCollect(out var ranks)) return false;
            var changed = false;
            foreach (var (key, entry) in ranks)
            {
                if (!_cache.TryGetValue(key, out var existing))
                {
                    _cache[key] = entry;
                    changed = true;
                    continue;
                }
                // 来源感知合并(v0.6.33,审查 P2#9):pnlrank 条目是"玩家当时查看难度的
                // 名次"写到全部 5 个桶上的近似值,runtime(TempRank)条目是精确分难度名次。
                // 旧版只按"名次更靠前"合并 → 第 2 轮 TempRank 缺数据时,近似的更小名次
                // 会把上一轮的精确名次污染掉(且与所示难度不符)。
                // 规则:近似不覆盖精确;精确总是覆盖近似;同源才按名次择优。
                var existingIsPnl = existing.PlayerId == "pnlrank";
                var newIsPnl = entry.PlayerId == "pnlrank";
                bool replace;
                if (newIsPnl && !existingIsPnl) replace = false;
                else if (!newIsPnl && existingIsPnl) replace = true;
                else replace = entry.Rank < existing.Rank;
                if (replace)
                {
                    _cache[key] = entry;
                    changed = true;
                }
            }
            return changed;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 运行时排名合并失败:{ex.Message}");
            return false;
        }
    }

    // v0.4 待实装:musedash.moe 玩家全量位次接口(覆盖 TempRankDataManager 懒加载缺口)。
    // 旧版预留的 RefreshAsync/SaveCache 已删除(死代码):谁误调就编译期失败。
}