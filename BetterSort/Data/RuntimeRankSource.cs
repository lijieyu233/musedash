using Il2Cpp;
using Il2CppAssets.Scripts.GameCore.Managers;
using Il2CppAssets.Scripts.UI.Panels;

namespace BetterSort.Data;

/// <summary>
/// 从游戏运行时的排名缓存读玩家位次:
/// <list type="bullet">
///   <item><c>TempRankDataManager.instance.m_SelfRankReportDatas</c> —— 官方排名的内存投影
///         (Euterpe 排名显示同源),懒加载,只覆盖本会话玩过/看过的歌</item>
///   <item><c>PnlRank.m_SelfRank</c> (v0.6.1 新增) —— 排行榜面板拉到的"本人排名" JSON
///         (键 = uid,值含 order 字段,DisplayRank = order + 1)。
///         TrueAbove1kRank mod 就是读它显示真实名次(含 999+ 名)——
///         补上 TempRankDataManager 的懒加载缺口</item>
/// </list>
/// 两个来源按"名次更靠前的赢"合并,查询端仍是 (uid, 0基难度) 键。
/// </summary>
internal static class RuntimeRankSource
{
    private static bool _diagDumped;
    private static bool _pnlShapeWarned;

    public static bool TryCollect(out Dictionary<string, LeaderboardRepository.LeaderboardCacheEntry> ranks)
    {
        ranks = new Dictionary<string, LeaderboardRepository.LeaderboardCacheEntry>();
        try
        {
            CollectTempRank(ranks);
            CollectPnlRank(ranks);
            return ranks.Count > 0;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] RuntimeRankSource 读取失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>源 1:TempRankDataManager 内存投影(1 基 selectDiff,键里含 uid)。</summary>
    private static void CollectTempRank(Dictionary<string, LeaderboardRepository.LeaderboardCacheEntry> ranks)
    {
        try
        {
            var mgr = TempRankDataManager.instance;
            if (mgr == null) return;
            var dict = mgr.m_SelfRankReportDatas;
            if (dict == null || dict.Count == 0) return;

            // 先快照进托管列表再处理:① 单条记录 interop 异常(对象失效)不再放弃整轮
            // 数据;② order 基数判定需要先看全量分布再做。
            var records = new List<(string Uid, int Diff, int Order, int Score, float Acc)>();
            var diffHist = new Dictionary<int, int>();
            var orderHist = new Dictionary<int, int>();
            foreach (var kvp in dict)
            {
                try
                {
                    var data = kvp.Value;
                    if (data == null) continue;
                    var uid = data.musicInfo != null ? data.musicInfo.uid : null;
                    if (string.IsNullOrEmpty(uid)) uid = kvp.Key; // 兜底:键里通常也含 uid

                    var diff = data.selectDiff;
                    var order = data.order;
                    diffHist.TryGetValue(diff, out var dc);
                    diffHist[diff] = dc + 1;
                    orderHist.TryGetValue(order, out var oc);
                    orderHist[order] = oc + 1;

                    records.Add((uid!, diff, order, data.score, data.accuracy));
                }
                catch { /* 单条记录对象失效,跳过该条 */ }
            }

            // order 基数自动判定(v0.6.33,审查 P1#6):TempRank 的 order 基数没有快照可
            // 查证(同文件 PnlRank 的 order 实测 0 基,同源数据按相反基数消费很危险)。
            // 用数据自证:order==0 若真实存在且其分数是全场最高 → 0 = 第 1 名(0 基),
            // 展示名次 = order+1;否则按 1 基消费(0/负 = 无效排名丢弃)。
            // 判定错了名次最多偏 1,Upsert 择优 + 下轮重判可自愈。
            var zeroBased = DetectOrderZeroBased(records);

            foreach (var r in records)
            {
                if (r.Diff < 1 || r.Diff > 5) continue; // 1 基难度假设;异常值丢弃
                if (zeroBased)
                {
                    if (r.Order < 0) continue; // -1 = 无排名
                    Upsert(ranks, $"{r.Uid}-{r.Diff - 1}", r.Order + 1, r.Score, r.Acc);
                }
                else
                {
                    if (r.Order <= 0) continue; // 0/负 = 没有有效排名
                    Upsert(ranks, $"{r.Uid}-{r.Diff - 1}", r.Order, r.Score, r.Acc);
                }
            }

            DumpDiagnosticsOnce(
                $"TempRankDataManager:记录={dict.Count} order按{(zeroBased ? "0" : "1")}基消费", diffHist, orderHist);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] TempRank 源读取失败:{ex.Message}");
        }
    }

    /// <summary>
    /// order 基数自证:存在 order==0 的记录且其最高分 &gt;= 所有 order&gt;0 记录的最高分
    /// → 0 表示第 1 名(0 基)。若实为 1 基,合法数据里不会出现 order==0,该条件自然
    /// 不成立,回落 1 基消费。
    /// </summary>
    private static bool DetectOrderZeroBased(
        List<(string Uid, int Diff, int Order, int Score, float Acc)> records)
    {
        var hasZero = false;
        var zeroBest = int.MinValue;
        var nonzeroBest = int.MinValue;
        foreach (var r in records)
        {
            if (r.Order == 0)
            {
                hasZero = true;
                if (r.Score > zeroBest) zeroBest = r.Score;
            }
            else if (r.Order > 0 && r.Score > nonzeroBest)
            {
                nonzeroBest = r.Score;
            }
        }
        return hasZero && zeroBest >= nonzeroBest;
    }

    /// <summary>
    /// 源 2:PnlRank.m_SelfRank(排行榜面板的本人排名,uid → JToken {order,...})。
    /// 注意该字典按 uid 键、不分难度(官方榜同曲各难度独立,但这里拿到的 token 里
    /// 可能没有难度信息——按 TrueAbove1kRank 的用法它只有 order)。
    /// 仅当目标 (uid,bucket) 尚无数据时才用(名次语义按当前查看的难度,不分难度地
    /// 写入会导致其它难度也显示这个名次)。为保守起见:只在没有 TempRank 数据时兜底。
    /// </summary>
    private static void CollectPnlRank(Dictionary<string, LeaderboardRepository.LeaderboardCacheEntry> ranks)
    {
        try
        {
            // FindObjectOfType 默认只找激活对象,而 Collect 的三个时机(进场景/开侧边栏/
            // 成绩刷新)大多不在排行榜打开瞬间——必须带 includeInactive 才能拿到
            // 已创建但被隐藏的 PnlRank 实例(m_SelfRank 数据在实例上还在)。
            var method = typeof(UnityEngine.Object).GetMethod(
                "FindObjectOfType", new[] { typeof(bool) });
            PnlRank? pnl = null;
            if (method != null)
            {
                var generic = method.MakeGenericMethod(typeof(PnlRank));
                pnl = generic.Invoke(null, new object[] { true }) as PnlRank;
            }
            if (pnl == null)
            {
                // 兜底:FindObjectsOfTypeAll 扫已加载场景(会带出 prefab,按已加载场景过滤)
                try
                {
                    var all = UnityEngine.Resources.FindObjectsOfTypeAll<PnlRank>();
                    foreach (var c in all)
                    {
                        if (c == null || c is not UnityEngine.Component comp) continue;
                        var go = comp.gameObject;
                        if (go != null && go.scene.IsValid() && go.scene.isLoaded) { pnl = c; break; }
                    }
                }
                catch { /* 本场景没有该类型 */ }
            }
            // 不能用 ?.:Il2Cpp fake-null
            if (pnl == null) return;
            var self = pnl.m_SelfRank;
            if (self == null || self.Count == 0) return;

            var n = 0;
            var shapeMiss = 0;
            foreach (var kv in self)
            {
                var uid = kv.Key;
                if (string.IsNullOrEmpty(uid)) continue;
                var token = kv.Value;
                if (token == null) continue;
                try
                {
                    // JToken.ToString() 是 JSON 文本;order 为 0 基,DisplayRank = order+1。
                    // 手动摘 "order" 字段(用 substring,避免引 Newtonsoft 进引用列表——
                    // 游戏 net6 目录里有 Newtonsoft.Json.dll 但保持依赖最小化)。
                    // v0.6.33 硬化:摘到 "order" 后必须紧跟 ':'(允许空白),否则继续找
                    // 下一处——防止昵称等字符串值里含 "order" 字面文本时摘错数字。
                    var json = token.ToString();
                    if (string.IsNullOrEmpty(json)) { shapeMiss++; continue; }
                    var colon = -1;
                    var idx = json.IndexOf("\"order\"", StringComparison.Ordinal);
                    while (idx >= 0)
                    {
                        var p = idx + "\"order\"".Length;
                        while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                        if (p < json.Length && json[p] == ':') { colon = p; break; }
                        idx = json.IndexOf("\"order\"", idx + 1, StringComparison.Ordinal);
                    }
                    if (colon < 0) { shapeMiss++; continue; }
                    // 解析整数(允许负号)
                    var start = colon + 1;
                    while (start < json.Length && (char.IsWhiteSpace(json[start]))) start++;
                    var end = start;
                    if (end < json.Length && (json[end] == '-' || json[end] == '+')) end++;
                    while (end < json.Length && char.IsDigit(json[end])) end++;
                    if (!int.TryParse(json[start..end], out var order0)) { shapeMiss++; continue; }
                    if (order0 < 0) continue; // -1 = 无排名

                    // PnlRank 的 token 不分难度,但名次语义只对玩家当时查看的难度成立。
                    // 必须只在"该 (uid,bucket) 完全没有 TempRank 数据"时兜底写入——
                    // 否则名次更高的其它难度记录会把 TempRank 的准确分难度名次污染掉。
                    // (跨轮污染由 LeaderboardRepository.ImportFromRuntime 的来源标记挡住)
                    for (var b = 0; b <= 4; b++)
                    {
                        if (ranks.ContainsKey($"{uid}-{b}")) continue;
                        ranks[$"{uid}-{b}"] = new LeaderboardRepository.LeaderboardCacheEntry
                        {
                            PlayerId = "pnlrank",
                            Rank = order0 + 1,
                            FetchedAt = DateTime.UtcNow,
                        };
                        n++;
                    }
                }
                catch { /* 单条解析失败不影响其它 */ shapeMiss++; }
            }
            if (n > 0) DumpDiagnosticsOnce($"PnlRank:条目={self.Count}", null, null);
            // v0.6.33:token 形态不符(整个 payload 摘不到 order)时给出一次性诊断,
            // 不再让整个来源静默失效
            if (n == 0 && shapeMiss > 0 && !_pnlShapeWarned)
            {
                _pnlShapeWarned = true;
                MelonLogger.Warning(
                    $"[BetterSort] PnlRank.m_SelfRank 的 {shapeMiss}/{self.Count} 条 token 里摘不到 order 字段,本来源本轮失效(payload 形态可能已变)");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] PnlRank 源读取失败:{ex.Message}");
        }
    }

    private static void Upsert(
        Dictionary<string, LeaderboardRepository.LeaderboardCacheEntry> ranks,
        string key, int rank, int score, float accuracy)
    {
        if (ranks.TryGetValue(key, out var existing))
        {
            if (rank >= existing.Rank) return; // 保留更靠前的名次
        }
        ranks[key] = new LeaderboardRepository.LeaderboardCacheEntry
        {
            PlayerId = "runtime",
            Rank = rank,
            Score = score,
            Accuracy = accuracy,
            FetchedAt = DateTime.UtcNow,
        };
    }

    private static void DumpDiagnosticsOnce(string head, Dictionary<int, int>? diffHist, Dictionary<int, int>? orderHist)
    {
        if (_diagDumped) return;
        _diagDumped = true;
        try
        {
            var hist = diffHist == null ? ""
                : " " + string.Join(" ", diffHist.OrderBy(kv => kv.Key).Select(kv => $"diff{kv.Key}={kv.Value}"));
            var ohist = orderHist == null ? ""
                : " " + string.Join(" ", orderHist.OrderBy(kv => kv.Key).Take(10).Select(kv => $"ord{kv.Key}={kv.Value}"));
            MelonLogger.Msg($"[BetterSort] 运行时排名源:{head}{hist}{ohist}");
        }
        catch { /* 诊断日志失败不影响功能 */ }
    }
}
