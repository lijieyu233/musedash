using BetterSort.Sort;
using MuseDashMirror;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppAssets.Scripts.Database;

namespace BetterSort.Data;

/// <summary>
/// 玩家最佳成绩(达成率 / 分数 / FC / AP)。数据源:
/// <list type="number">
///   <item><c>RuntimeScoreSource</c> —— 游戏运行时成绩库(存档的内存投影,
///         含全部历史,权威数据源)。v0.4.3 起:历史成绩全靠它,修掉"日志只留最近几个
///         文件导致老歌全是 0.00%/0"的数据获取不全问题。只在内存叠加,不写入
///         scores.json(每次刷新从游戏重新收集,不怕判定假设出错后残留坏数据)</item>
///   <item><c>LogScoreParser</c> —— 扫游戏日志 <c>%LocalAppData%Low\PeroPeroGames\MuseDash\Logs\*.log</c>
///         拿到 (musicUid, 0基难度) 的最佳成绩。进入选曲场景时会增量重扫,本会话新成绩即时生效。
///         FC 标记目前只有这里有(SavedSongResult 不带 FC 位),两个来源按键取最优合并</item>
///   <item><c>PlayerData.History</c> —— 兜底:最近玩过的曲目 UID 列表</item>
/// </list>
/// </summary>
internal static class ScoreRepository
{
    private static Dictionary<string, LogScoreParser.ScoreEntry> _cache = new();
    // H1 修复:主线程 GetBest/GetBestAny 与后台线程(MergeRuntimeScores、Refresh 未来
    // 移到 async 后)对 _cache 的非原子读写会抛 InvalidOperationException;
    // 用 lock 把所有读写串起来,简单可靠。
    private static readonly object _cacheLock = new();
    private static volatile bool _loaded;
    private static volatile bool _loadFailed;

    // 诊断限流:运行时合并每次刷新都会跑(进选曲场景/开窗都会 Refresh),
    // 合并条数日志只打前 3 次,避免刷屏
    private static int _mergeLogCount;

    // runtime 合并结果的水位快照(v0.6.28 审计修复):Refresh 每轮都用"纯日志"字典
    // 整体替换 _cache,上一轮已合并进来的 runtime 条目会从 _cache"消失"。若只按
    // "_cache 里缺这个 key"判定变化,老玩家(日志保留期外的成绩只有 runtime 来源有)
    // 每轮都判 changed → InvalidateSongCache 每次进选曲/开窗都触发,v0.6.28 的
    // SongInfo 构建缓存优化被完全架空。只有 runtime 内容相对水位有真实新增/变优
    // 才算变化。全部在 _cacheLock 内访问(主线程)。
    private static Dictionary<string, LogScoreParser.ScoreEntry>? _runtimeWatermark;

    // 把 PlayerData.History 缓存成 HashSet,O(1) Contains 查询
    // (Il2Cpp 列表 foreach 每次都分配新 enumerator,且跨托管边界)
    private static HashSet<string>? _historySet;
    private static double _historyCapturedAt;
    // v0.6.26:防御性加锁——目前 main thread only,但未来如允许后台线程
    // 查 HasPlayed(例如侧边栏预热排序时不阻塞),这两个字段会裸奔。
    private static readonly object _historyLock = new();

    public static string CacheDir =>
        Path.Combine(MelonEnvironment.UserDataDirectory, "BetterSort");

    /// <summary>
    /// 加载玩家分数缓存(从游戏日志解析),并尝试叠加运行时成绩库。
    /// </summary>
    public static void Load()
    {
        if (_loaded || _loadFailed) return;
        try
        {
            // H1:换字典引用本身不需要锁(_cache 是引用,赋值原子),但后续
            // MergeRuntimeScores 会通过 _cache.TryGetValue 读,锁内换更稳。
            var fresh = LogScoreParser.ParseAll(out _);
            lock (_cacheLock) { _cache = fresh; }
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            MelonLogger.Warning($"[BetterSort] ScoreRepository.Load 失败:{ex.Message}");
        }
        finally
        {
            _loaded = true;
        }
        MergeRuntimeScores();
        Patches.SortPatch.InvalidateSongCache(); // 首次载入完成后按当前数据构建
    }

    /// <summary>强制重新扫描日志并更新缓存（增量:只扫上次缓存后新写入的日志文件）,
    /// 再叠加一次运行时成绩库。供进入选曲场景/开窗时调用:
    /// 本会话新打的成绩两条来源都能即时生效。
    /// <para>v0.6.28:只有日志/运行时/榜单任一来源有真实变化才失效 SongInfo 构建
    /// 缓存——普通转场(进/出详情页)无新数据时,不再触发下一次列表重建的全曲库
    /// BuildSongInfo 尖峰。</para></summary>
    public static void Refresh()
    {
        var dataChanged = false;
        try
        {
            var fresh = LogScoreParser.ParseAll(out _);
            lock (_cacheLock) { _cache = fresh; } // H1
            dataChanged = LogScoreParser.LastScanFoundNewData;
            _loadFailed = false;
            _loaded = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] ScoreRepository.Refresh 失败:{ex.Message}");
        }
        if (MergeRuntimeScores()) dataChanged = true;
        ChartNotesRepository.SaveIfDirty(); // 本轮日志扫描发现新物量观测时落盘
        if (LeaderboardRepository.ImportFromRuntime()) dataChanged = true;
        if (dataChanged) Patches.SortPatch.InvalidateSongCache();
        // 顺便重试 moe 排名:日志里有账号 ID 后会异步拉取(避免开窗时拉取阻塞 UI 线程)
        if (MoeRankRepository.PlayerId != LogScoreParser.AccountId && !string.IsNullOrEmpty(LogScoreParser.AccountId))
            _ = MoeRankRepository.RefreshAsync();
    }

    /// <summary>
    /// 把运行时成绩库(<see cref="RuntimeScoreSource"/>)按"双键取最优"叠加进缓存。
    /// 只改内存里的 _cache,不写 scores.json——运行时数据每次都能从游戏重新收集,
    /// 持久化它反而会在判定假设(难度基数/刻度)出错时把坏数据焊死在缓存里。
    /// 游戏还没加载完存档时静默跳过,下次 Refresh 重试。
    /// <para>返回 runtime 内容相对上一轮水位是否有真实新增/变优(v0.6.28:供 Refresh
    /// 判断是否需要失效 SongInfo 构建缓存)。注意不能拿"合并进 _cache 时新增了几条"
    /// 当变化信号——Refresh 每轮先用纯日志字典整体替换 _cache,老玩家的 runtime 条目
    /// 每轮都会"重新新增",那个信号恒为 true。</para>
    /// </summary>
    private static bool MergeRuntimeScores()
    {
        try
        {
            // H1:runtime 收集本身走 IComparer 之外的遍历,但内部分配出来的字典
            // 独立,主线程读 _cache 仍需锁——RuntimeScoreSource.TryCollect 把 _cache
            // 传进去做交叉验证,所以整个调用都在锁内做。
            Dictionary<string, LogScoreParser.ScoreEntry> runtime;
            int before;
            var changed = false;
            lock (_cacheLock)
            {
                if (!RuntimeScoreSource.TryCollect(_cache, out runtime)) return false;
                before = _cache.Count;

                // 先做水位对照:runtime 与上一轮已合并水位逐条比,有新 key 或值变优才算真变化
                var watermark = _runtimeWatermark;
                if (watermark == null)
                {
                    changed = runtime.Count > 0; // 首次合并:有数据即变化
                }
                else
                {
                    foreach (var kvp in runtime)
                    {
                        if (!watermark.TryGetValue(kvp.Key, out var prev) || RuntimeBetterThan(kvp.Value, prev))
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                // 无论是否"变化"都要执行合并:Refresh 已把 _cache 换成纯日志字典,
                // runtime 条目必须重新叠加进去
                foreach (var kvp in runtime)
                {
                    if (!_cache.TryGetValue(kvp.Key, out var existing))
                    {
                        _cache[kvp.Key] = kvp.Value;
                        continue;
                    }
                    // 双键择优:分数/达成率取最高,FC/AP 取或
                    if (kvp.Value.BestScore is { } s && s > (existing.BestScore ?? int.MinValue))
                    {
                        existing.BestScore = s;
                    }
                    if (kvp.Value.BestAccuracy is { } a && a > (existing.BestAccuracy ?? float.MinValue))
                    {
                        existing.BestAccuracy = a;
                    }
                    if (kvp.Value.IsFullCombo && !existing.IsFullCombo)
                    {
                        existing.IsFullCombo = true;
                    }
                    if (kvp.Value.IsAllPerfect && !existing.IsAllPerfect)
                    {
                        existing.IsAllPerfect = true;
                    }
                }

                // 更新水位。必须克隆:_cache 里新 key 直接插的是 runtime 的条目对象,
                // 后续合并在 _cache 条目上改字段,水位共享引用会跟着变、失去对照意义
                var wm = new Dictionary<string, LogScoreParser.ScoreEntry>(runtime.Count);
                foreach (var kvp in runtime) wm[kvp.Key] = CloneEntry(kvp.Value);
                _runtimeWatermark = wm;
            }

            if (runtime.Count > 0 && before > 0 && _mergeLogCount < 3)
            {
                _mergeLogCount++;
                MelonLogger.Msg($"[BetterSort] 运行时成绩合并:日志 {before} 条 → 合并后 {_cache.Count} 条");
            }
            return changed;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 运行时成绩合并失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>runtime 新值相对旧水位是否"变优"(双键择优语义:分数/达成率取高,FC/AP 取或)。</summary>
    private static bool RuntimeBetterThan(LogScoreParser.ScoreEntry next, LogScoreParser.ScoreEntry prev) =>
        (next.BestScore is { } s && s > (prev.BestScore ?? int.MinValue)) ||
        (next.BestAccuracy is { } a && a > (prev.BestAccuracy ?? float.MinValue)) ||
        (next.IsFullCombo && !prev.IsFullCombo) ||
        (next.IsAllPerfect && !prev.IsAllPerfect);

    private static LogScoreParser.ScoreEntry CloneEntry(LogScoreParser.ScoreEntry e) => new()
    {
        BestScore = e.BestScore,
        BestAccuracy = e.BestAccuracy,
        IsFullCombo = e.IsFullCombo,
        IsAllPerfect = e.IsAllPerfect,
        PlayedAt = e.PlayedAt,
    };

    /// <summary>
    /// 给定 (musicUid, bucket) 返回玩家的最佳记录。
    /// </summary>
    public static ScoreRecord GetBest(string musicUid, DifficultyBucket bucket)
    {
        // 必须加 Load 守卫(原代码缺失,导致 Load 失败时 GetBest 返回空 record 而没人知道)
        if (!_loaded) Load();

        var record = new ScoreRecord();

        try
        {
            var key = $"{musicUid}-{(int)bucket}";
            LogScoreParser.ScoreEntry? entry;
            lock (_cacheLock)
            {
                _cache.TryGetValue(key, out entry);
            }
            if (entry != null)
            {
                record.HasPlayed = true;
                // 保留 null（未知）而不是 coerce 成 0:coerce 成 0 会让面板显示
                // "0.00%/0 分"并按"打过且成绩为零"参与排序。
                record.BestScore = entry.BestScore;
                record.BestAccuracy = entry.BestAccuracy;
                record.IsFullCombo = entry.IsFullCombo;
                record.IsAllPerfect = entry.IsAllPerfect;
                return record;
            }

            // 兜底:PlayerData.History 粗判定最近玩过
            record.HasPlayed = HistoryContains(musicUid);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] ScoreRepository.GetBest({musicUid},{bucket}) 失败:{ex.Message}");
        }

        return record;
    }

    /// <summary>
    /// 跨全部 5 个难度桶取该曲的最佳记录(达成率最高优先,平局比分数)。
    /// <para>
    /// 用于难度筛选"未锁定"(全部)时:旧版固定回退大触档,玩家在高手/弹幕打的歌
    /// 整行全是 "—",看起来像数据缺失。改成取最佳成绩所在的难度,行内
    /// 档位/等级/定数/成绩一起跟随该难度,保证打过就有数据。
    /// 返回 bucket = 记录所在难度;完全没打过时 = <paramref name="fallbackBucket"/>。
    /// </para>
    /// </summary>
    public static (ScoreRecord Record, DifficultyBucket Bucket) GetBestAny(
        string musicUid, DifficultyBucket fallbackBucket)
    {
        if (!_loaded) Load();

        var record = new ScoreRecord();
        try
        {
            int? bestBucket = null;
            var bestAcc = float.MinValue;
            var bestScore = int.MinValue;
            LogScoreParser.ScoreEntry? winner = null;
            lock (_cacheLock)
            {
                for (var b = 0; b <= (int)DifficultyBucket.Danmaku; b++)
                {
                    if (!_cache.TryGetValue($"{musicUid}-{b}", out var e)) continue;
                    var acc = e.BestAccuracy ?? float.MinValue;
                    var score = e.BestScore ?? int.MinValue;
                    if (acc > bestAcc || (acc == bestAcc && score > bestScore))
                    {
                        bestAcc = acc;
                        bestScore = score;
                        bestBucket = b;
                        winner = e;
                    }
                }
            }

            if (bestBucket.HasValue && winner != null)
            {
                record.HasPlayed = true;
                record.BestScore = winner.BestScore;
                record.BestAccuracy = winner.BestAccuracy;
                record.IsFullCombo = winner.IsFullCombo;
                record.IsAllPerfect = winner.IsAllPerfect;
                return (record, (DifficultyBucket)bestBucket.Value);
            }

            record.HasPlayed = HistoryContains(musicUid);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] ScoreRepository.GetBestAny({musicUid}) 失败:{ex.Message}");
        }

        return (record, fallbackBucket);
    }

    /// <summary>
    /// 缓存 PlayerData.History 5 秒。5 秒后失效,允许游戏运行时新增曲目进 history。
    /// </summary>
    private static bool HistoryContains(string musicUid)
    {
        try
        {
            // TickCount64 单调递增且 64 位不会回绕（Environment.TickCount 是 int,
            // 系统连续运行约 24.9 天后回绕为负,会让这里的 5 秒缓存永久失效或永久命中）
            var now = Environment.TickCount64 / 1000.0;
            lock (_historyLock)
            {
                if (_historySet == null || now - _historyCapturedAt > 5.0)
                {
                    _historySet = new HashSet<string>(StringComparer.Ordinal);
                    var history = PlayerData.History;
                    if (history != null)
                    {
                        foreach (var h in history)
                        {
                            if (h is string s) _historySet.Add(s);
                        }
                    }
                    _historyCapturedAt = now;
                }
                return _historySet.Contains(musicUid);
            }
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 一首曲在某个难度桶上的玩家最佳记录。
/// </summary>
internal sealed class ScoreRecord
{
    /// <summary>玩家是否打过(出现在日志或 History 列表)。</summary>
    public bool HasPlayed { get; set; }

    /// <summary>该桶是否拿到 FC。</summary>
    public bool IsFullCombo { get; set; }

    /// <summary>该桶是否拿到 AP(v0.2 日志拿不到,v1.x 用 .sav)。</summary>
    public bool IsAllPerfect { get; set; }

    /// <summary>最佳分数。null 表示未知(打过但日志缺字段)。</summary>
    public int? BestScore { get; set; }

    /// <summary>最佳达成率(0–100 百分比)。null 表示未知(打过但日志缺字段)。</summary>
    public float? BestAccuracy { get; set; }
}