using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterSort.Data;

/// <summary>
/// 谱面总物量缓存(一次不破连击的连击数上限),落盘 <c>notes.json</c>。
/// <para>
/// 为什么需要:存档记录(<c>SavedSongResult</c>)不带 FC 位,只有最佳一次的
/// <c>combo</c>;而 FC ⇔ 该次游玩 miss==0 ⇔ combo 达到谱面总物量。
/// 游戏日志里两类事件能提供物量真值:
/// </para>
/// <list type="bullet">
///   <item>排行榜同步事件(任意玩家的榜内记录,含 miss/combo 字段)——miss==0
///         的记录 combo 即物量</item>
///   <item>本人成绩事件(result_full_combo==true)——result_combo 即物量</item>
/// </list>
/// <para>
/// 实测注:不同角色/精灵的拳头键物量会让同一谱面的 FC combo 相差 1
/// (样本 2-1 大触:本人 FC 918,他人 FC 919),所以消费端用
/// <c>combo ≥ total - 1</c> 判定,见 <see cref="RuntimeScoreSource"/>。
/// </para>
/// </summary>
internal static class ChartNotesRepository
{
    private static readonly Dictionary<string, int> _totals = new();
    private static readonly object _totalsLock = new();
    private static bool _loaded;
    private static bool _dirty;
    // v0.6.33(审查 P2):全量种子扫过但一条观测都没捞到(纯离线/新号,日志里没有
    // FC 游玩与 miss==0 榜内记录)时置位——否则 NeedsFullSeed 恒真,每次进选曲 +
    // 每次开侧边栏都全量重扫所有日志。历史日志不会回写,种子一次即为最终结论。
    private static bool _seedFoundNothing;

    private static string CachePath =>
        Path.Combine(MelonEnvironment.UserDataDirectory, "BetterSort", "notes.json");

    /// <summary>登记一个物量观测。取更大值(物量是常量,观测误差只会偏小)。线程安全。</summary>
    public static void OfferTotal(string uid, int bucket, int combo)
    {
        if (string.IsNullOrEmpty(uid) || combo <= 0) return;
        if (bucket < 0 || bucket > (int)Sort.DifficultyBucket.Danmaku) return;
        var key = $"{uid}-{bucket}";
        lock (_totalsLock)
        {
            if (_totals.TryGetValue(key, out var existing) && combo <= existing) return;
            _totals[key] = combo;
            _dirty = true;
        }
    }

    /// <summary>查询谱面总物量;无记录返回 false。</summary>
    public static bool TryGetTotal(string uid, int bucket, out int total)
    {
        total = 0;
        if (string.IsNullOrEmpty(uid)) return false;
        lock (_totalsLock)
        {
            return _totals.TryGetValue($"{uid}-{bucket}", out total) && total > 0;
        }
    }

    /// <summary>当前缓存的物量条数(诊断/种子判定用)。</summary>
    public static int Count
    {
        get { lock (_totalsLock) return _totals.Count; }
    }

    /// <summary>
    /// 缓存为空 = 升级后首次运行,需要全量种子扫描。注意调用顺序:
    /// Main 里必须先 <see cref="LoadCache"/> 再触发 ParseAll,否则每次启动都会重扫。
    /// 种子扫过但 0 观测(<see cref="MarkSeedResult"/>)后不再重复种子。
    /// </summary>
    public static bool NeedsFullSeed => _loaded && Count == 0 && !_seedFoundNothing;

    /// <summary>种子扫描结束后由 LogScoreParser 调用:foundAnything = 本会话累计是否捞到观测。</summary>
    public static void MarkSeedResult(bool foundAnything)
    {
        if (!foundAnything) _seedFoundNothing = true;
    }

    public static void LoadCache()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var path = CachePath;
            if (!File.Exists(path)) return;
            var doc = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path, Encoding.UTF8));
            if (doc == null) return;
            lock (_totalsLock)
            {
                foreach (var (k, v) in doc)
                    if (v > 0) _totals[k] = v;
            }
            MelonLogger.Msg($"[BetterSort] 物量缓存:{Count} 条");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] notes.json 缓存损坏,忽略:{ex.Message}");
        }
    }

    /// <summary>有新观测时原子写盘(ScoreRepository.Refresh 末尾调用)。线程安全。</summary>
    public static void SaveIfDirty()
    {
        // 先抢锁判断 dirty 与拿快照,持锁时间最短(快照 + dirty=false 都得锁内做,
        // 避免"判断时 dirty=true、序列化时另一个线程又改了字典"抛 InvalidOperationException)
        Dictionary<string, int> snapshot;
        lock (_totalsLock)
        {
            if (!_dirty) return;
            snapshot = new Dictionary<string, int>(_totals);
            _dirty = false;
        }
        try
        {
            var cachePath = CachePath;
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tmp = cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot), Encoding.UTF8);
            if (File.Exists(cachePath)) File.Replace(tmp, cachePath, null);
            else File.Move(tmp, cachePath);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] notes.json 写缓存失败:{ex.Message}");
        }
    }
}
