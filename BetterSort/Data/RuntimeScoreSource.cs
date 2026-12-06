using BetterSort.Sort;
using Il2Cpp;
using Il2CppAssets.Scripts.GameCore.Managers;
using Il2CppAssets.Scripts.Helpers;

namespace BetterSort.Data;

/// <summary>
/// 从游戏运行时的成绩库读玩家全部历史最佳成绩:
/// <c>MusicTagHelper.s_AdditionalConditionsMgr.m_CompleteSongInfos</c>
/// (Dictionary&lt;uid, List&lt;SavedSongResult&gt;&gt;)。
/// <para>
/// 这是游戏存档在内存里的权威投影——选曲界面的"未通关/未FC/无S/未AP"筛选
/// 就是靠它做的,包含玩家**全部历史**(按 uid × 难度),数据完整性远高于日志扫描
/// (游戏只保留最近几个日志文件,更早的成绩在日志里根本不存在,这就是
/// "数据获取不全"的根因)。
/// </para>
/// <para>
/// SavedSongResult 字段:uid / evaluate(int) / score(long) / combo(int) /
/// accuracy(float) / accuracyStr(string) / clear(float) / difficultyLevel(int)。
/// 其中 difficultyLevel 的基数(0 基/1 基)和 accuracy 的刻度(0-1 / 0-100)没有官方文档,
/// 这里用日志缓存做**交叉验证自动判定**:对两种假设分别统计与日志键/达成率的吻合数,
/// 取吻合多的一边;吻合不足时回退默认假设并把分布打进诊断日志,便于后续核对。
/// </para>
/// <para>
/// 注意:该数据只在游戏加载完存档后可用(选曲场景时一定已就绪),所以
/// <see cref="TryCollect"/> 随时可能返回 false,调用方要能容忍并等下次刷新重试。
/// </para>
/// </summary>
internal static class RuntimeScoreSource
{
    // 诊断日志一次性开关:分布/样例/校验结论只在每会话第一条里打,避免刷屏
    private static bool _diagDumped;

    /// <summary>
    /// 收集运行时成绩。返回 false 表示数据源暂不可用(manager 未初始化 / 字典为空)。
    /// <paramref name="logEntries"/> 是日志解析结果,只用于交叉验证,不被修改。
    /// </summary>
    public static bool TryCollect(
        Dictionary<string, LogScoreParser.ScoreEntry> logEntries,
        out Dictionary<string, LogScoreParser.ScoreEntry> runtime)
    {
        runtime = new Dictionary<string, LogScoreParser.ScoreEntry>();
        try
        {
            var mgr = MusicTagHelper.s_AdditionalConditionsMgr;
            if (mgr == null) return false;
            var infos = mgr.m_CompleteSongInfos;
            if (infos == null || infos.Count == 0) return false;

            // ---- 第一遍:摊平成原始记录 ----
            var recs = new List<RawRec>(infos.Count * 2);
            var dlHist = new Dictionary<int, int>();
            var accStrCount = 0;
            foreach (var pair in infos)
            {
                var uid = pair.Key;
                if (string.IsNullOrEmpty(uid)) continue;
                var list = pair.Value;
                if (list == null) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    var dl = r.difficultyLevel;
                    dlHist.TryGetValue(dl, out var c);
                    dlHist[dl] = c + 1;

                    float? accFromStr = ParseAccuracyStr(r.accuracyStr);
                    if (accFromStr.HasValue) accStrCount++;

                    recs.Add(new RawRec
                    {
                        Uid = uid,
                        Dl = dl,
                        Score = ClampToInt(r.score),
                        AccRaw = r.accuracy,
                        AccFromStr = accFromStr,
                        Evaluate = r.evaluate,
                        Clear = r.clear,
                        Combo = r.combo,
                    });
                }
            }

            if (recs.Count == 0) return false;

            // ---- 难度基数判定:bucket = dl-1(1 基,与日志 music_difficulty 同体系)
            //      vs bucket = dl(0 基)。数哪个假设能命中更多日志缓存键。 ----
            var hits1 = CountLogKeyHits(recs, logEntries, offset: 1);
            var hits0 = CountLogKeyHits(recs, logEntries, offset: 0);
            int offset;
            string offsetEvidence;
            if (hits1 > hits0) { offset = 1; offsetEvidence = $"{hits1}>{hits0}"; }
            else if (hits0 > hits1) { offset = 0; offsetEvidence = $"{hits0}>{hits1}"; }
            else { offset = 1; offsetEvidence = hits1 > 0 ? $"平局取1基({hits1})" : $"无日志重叠(各{hits1}),默认1基"; }

            // ---- 达成率刻度判定:优先 accuracyStr(游戏显示串,必为 0-100 百分比);
            //      没串的字段用日志配对判定 ×1 还是 ×100;连配对都不够再用中位数启发式。 ----
            float scale;
            string scaleEvidence;
            var paired = CollectAccPairs(recs, logEntries, offset);
            if (paired.Count >= 3)
            {
                var d1 = MedianAbsDiff(paired, 1f);
                var d100 = MedianAbsDiff(paired, 100f);
                if (d100 < d1) { scale = 100f; scaleEvidence = $"×100 中位差{d100:0.##} < ×1 中位差{d1:0.##}({paired.Count} 对)"; }
                else { scale = 1f; scaleEvidence = $"×1 中位差{d1:0.##} <= ×100 中位差{d100:0.##}({paired.Count} 对)"; }
            }
            else
            {
                // 启发式:非零达成率中位数 > 1.01 视为已是 0-100,否则是 0-1 小数
                var nonzero = recs.Where(r => r.AccRaw > 0.0001f).Select(r => r.AccRaw).ToList();
                nonzero.Sort();
                var med = nonzero.Count > 0 ? nonzero[nonzero.Count / 2] : 0f;
                scale = med > 1.01f ? 1f : 100f;
                scaleEvidence = $"配对不足({paired.Count}),中位数{med:0.###} 启发式";
            }

            // ---- 第二遍:合成最佳成绩条目 ----
            var fcRebuilt = 0;
            foreach (var r in recs)
            {
                var bucket = r.Dl - offset;
                if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;

                float? acc;
                if (r.AccFromStr.HasValue) acc = r.AccFromStr;
                else if (r.AccRaw != 0f) acc = r.AccRaw * scale;
                else acc = null;

                // AP ⇔ 达成率 100%(runtime accStr 精确,≥99.995 容忍浮点)。
                // FC 重建(v0.6.25):存档 SavedSongResult 只有 7 个字段(uid/evaluate/
                //   score/combo/accuracy/accuracyStr/clear),不带 FC 位——这是"历史 FC
                //   只有日志里有"的根因。实测(与榜内 miss 字段交叉验证):存档的
                //   combo 是最佳一次的连击数,FC ⇔ 该次 miss==0 ⇔ combo 达到谱面物量。
                //   物量来自 ChartNotesRepository(日志里的 FC 游玩与榜内 miss==0 记录)。
                //   容差 -1:拳头键物量随角色/精灵浮动(实测 2-1 大触本人 FC 918、他人 919)。
                var isAp = acc >= 99.995f;
                var isFc = isAp;
                if (!isFc && r.Combo > 0 && ChartNotesRepository.TryGetTotal(r.Uid, bucket, out var total))
                {
                    if (r.Combo >= total - 1) { isFc = true; fcRebuilt++; }
                }

                var key = $"{r.Uid}-{bucket}";
                if (!runtime.TryGetValue(key, out var entry))
                {
                    runtime[key] = new LogScoreParser.ScoreEntry
                    {
                        BestScore = r.Score,
                        BestAccuracy = acc,
                        IsFullCombo = isFc,
                        IsAllPerfect = isAp,
                        PlayedAt = DateTime.UtcNow,
                    };
                }
                else
                {
                    // 理论上同 (uid,难度) 只有一条;防御性取优
                    if (r.Score > (entry.BestScore ?? int.MinValue)) entry.BestScore = r.Score;
                    if (acc.HasValue && acc > (entry.BestAccuracy ?? float.MinValue))
                    {
                        entry.BestAccuracy = acc;
                        if (acc >= 99.995f) { entry.IsFullCombo = true; entry.IsAllPerfect = true; }
                    }
                }
            }
            DumpClearSongMapDiagnostics(fcRebuilt);

            DumpDiagnosticsOnce(recs, dlHist, accStrCount, offset, offsetEvidence, scale, scaleEvidence, runtime.Count, logEntries);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] RuntimeScoreSource 读取失败:{ex.Message}");
            return false;
        }
    }

    private sealed class RawRec
    {
        public string Uid = string.Empty;
        public int Dl;
        public int Score;
        public float AccRaw;
        public float? AccFromStr;
        public int Evaluate;
        public float Clear;
        public int Combo;
    }

    private static int CountLogKeyHits(
        List<RawRec> recs, Dictionary<string, LogScoreParser.ScoreEntry> logEntries, int offset)
    {
        var hits = 0;
        foreach (var r in recs)
        {
            var bucket = r.Dl - offset;
            if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;
            if (logEntries.ContainsKey($"{r.Uid}-{bucket}")) hits++;
        }
        return hits;
    }

    /// <summary>收集 (运行时达成率原始值, 日志达成率) 配对,用于刻度判定。</summary>
    private static List<(float raw, float logAcc)> CollectAccPairs(
        List<RawRec> recs, Dictionary<string, LogScoreParser.ScoreEntry> logEntries, int offset)
    {
        var pairs = new List<(float, float)>();
        foreach (var r in recs)
        {
            if (r.AccRaw <= 0.0001f) continue;
            var bucket = r.Dl - offset;
            if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;
            if (!logEntries.TryGetValue($"{r.Uid}-{bucket}", out var e)) continue;
            if (e.BestAccuracy is not { } logAcc || logAcc <= 0) continue;
            pairs.Add((r.AccRaw, logAcc));
        }
        return pairs;
    }

    private static float MedianAbsDiff(List<(float raw, float logAcc)> pairs, float scale)
    {
        var diffs = new List<float>(pairs.Count);
        foreach (var (raw, logAcc) in pairs) diffs.Add(Math.Abs(raw * scale - logAcc));
        diffs.Sort();
        return diffs[diffs.Count / 2];
    }

    /// <summary>accuracyStr 形如 "99.14%";提取数字部分按 0-100 解析。解析失败返回 null。</summary>
    private static float? ParseAccuracyStr(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsDigit(ch) || (ch == '.' && sb.Length > 0)) sb.Append(ch);
            else if (sb.Length > 0) break;
        }
        return sb.Length > 0 && float.TryParse(sb.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : null;
    }

    private static int ClampToInt(long v) => v > int.MaxValue ? int.MaxValue : v < 0 ? 0 : (int)v;

    private static string TruncateDiag(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// 打某首歌在指定难度桶上的成就 config(每条:索引 / 成就uid / conditionType / 是否已达成)。
    /// m_CompleteAchiDic 的条目形如 "{uid}-{easy|normal|hard|special}-{index}",
    /// 把"已达成位"与日志已知的 FC/AP 状态对上,就能确定哪个 conditionType 代表 FC/AP,
    /// 然后用 m_CompleteAchiDic 还原全部历史 FC/AP 标记。
    /// </summary>
    private static void DumpAchievementConfigFor(string uid, int bucket)
    {
        try
        {
            var mgr = Il2CppAssets.Scripts.Helpers.MusicTagHelper.s_AdditionalConditionsMgr;
            // 不能用 ?.:Il2Cpp 对象 fake-null 时 ?. 会调进 native
            if (mgr == null) return;
            var cfg = mgr.m_CfgStageAchievement;
            if (cfg == null)
            {
                MelonLogger.Msg($"[BetterSort]     成就config:{uid} 不可用(m_CfgStageAchievement 为空)");
                return;
            }
            var info = cfg.GetAchievementInfoByMusicUid(uid);
            if (info == null)
            {
                MelonLogger.Msg($"[BetterSort]     成就config:{uid} 无成就配置");
                return;
            }

            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppAssets.Scripts.Structs.StageAchievement>? arr = bucket switch
            {
                0 => info.easy,
                1 => info.normal,
                2 => info.hard,
                3 => info.special,
                _ => null, // 弹幕(4)没有 config 数组
            };
            if (arr == null)
            {
                MelonLogger.Msg($"[BetterSort]     成就config:{uid} bucket{bucket} 无数组");
                return;
            }

            Il2CppSystem.Collections.Generic.List<string>? achieved = null;
            var achiDic = mgr!.m_CompleteAchiDic;
            if (achiDic != null && achiDic.TryGetValue(uid, out var list)) achieved = list;

            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < arr.Length; i++)
            {
                var a = arr[i];
                if (a == null) continue;
                var done = false;
                if (achieved != null)
                {
                    for (var k = 0; k < achieved.Count; k++)
                        if (achieved[k] == a.uid) { done = true; break; }
                }
                sb.Append($"[{i}]{a.uid} cond={a.conditionType}{(done ? "✓" : "✗")} ");
            }
            MelonLogger.Msg($"[BetterSort]     成就config:{uid} bucket{bucket} {sb}");
        }
        catch (Exception ex)
        {
            MelonLogger.Msg($"[BetterSort]     成就config:{uid} 读取失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 一次性诊断:游戏自己的 <c>m_ClearSongMap</c>(HashSet&lt;string&gt;)可能是
    /// 官方 FC 集合——把内容样例和与物量重建结果的吻合度打进日志,为将来
    /// 直接读官方集合(覆盖所有历史)积累证据。
    /// </summary>
    private static void DumpClearSongMapDiagnostics(int fcRebuilt)
    {
        if (_clearMapDumped) return;
        _clearMapDumped = true;
        try
        {
            var mgr = MusicTagHelper.s_AdditionalConditionsMgr;
            if (mgr == null) return;
            var set = mgr.m_ClearSongMap;
            if (set == null)
            {
                MelonLogger.Msg("[BetterSort] m_ClearSongMap 不可用(null)");
                return;
            }
            var samples = new List<string>();
            foreach (var s in set)
            {
                if (samples.Count < 5) samples.Add(s);
            }
            MelonLogger.Msg($"[BetterSort] m_ClearSongMap:count={set.Count} 样例=[{string.Join(", ", samples)}] " +
                            $"FC物量重建={fcRebuilt} 条(对照日志 FC 真值可判定该集合语义)");
        }
        catch (Exception ex)
        {
            MelonLogger.Msg($"[BetterSort] m_ClearSongMap 读取失败:{ex.Message}");
        }
    }

    private static bool _clearMapDumped;

    private static void DumpDiagnosticsOnce(
        List<RawRec> recs, Dictionary<int, int> dlHist, int accStrCount,
        int offset, string offsetEvidence, float scale, string scaleEvidence,
        int runtimeCount, Dictionary<string, LogScoreParser.ScoreEntry> logEntries)
    {
        if (_diagDumped) return;
        _diagDumped = true;
        try
        {
            var hist = string.Join(" ", dlHist.OrderBy(kv => kv.Key).Select(kv => $"dl{kv.Key}={kv.Value}"));
            MelonLogger.Msg($"[BetterSort] 运行时成绩源:uid 数={recs.Select(r => r.Uid).Distinct().Count()} 记录数={recs.Count} {hist} accStr非空={accStrCount}");

            for (var i = 0; i < Math.Min(2, recs.Count); i++)
            {
                var r = recs[i];
                MelonLogger.Msg($"[BetterSort]   样例:uid={r.Uid} dl={r.Dl} score={r.Score} acc={r.AccRaw} accStr解析={(r.AccFromStr?.ToString() ?? "<无>")} evaluate={r.Evaluate} clear={r.Clear} combo={r.Combo}");
            }

            // FC 语义侦查:日志里有 FC/AP 标记的 (uid,难度),对照运行时的 evaluate/clear/combo。
            // 日志 IsFullCombo=true 而 acc<100 的条目是"非 AP 的 FC",evaluate/clear 若能区分
            // 它们,就能还原全部历史 FC 标记。
            var fcShown = 0;
            foreach (var r in recs)
            {
                if (fcShown >= 3) break;
                var bucket = r.Dl - offset;
                if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;
                if (!logEntries.TryGetValue($"{r.Uid}-{bucket}", out var e)) continue;
                if (!e.IsFullCombo || (e.BestAccuracy ?? 0) >= 99.995f) continue; // 只要"非AP的FC"
                MelonLogger.Msg($"[BetterSort]   FC样本(日志FC,acc={e.BestAccuracy:0.##}):uid={r.Uid} dl={r.Dl} evaluate={r.Evaluate} clear={r.Clear} combo={r.Combo} acc={r.AccRaw}");
                DumpAchievementConfigFor(r.Uid, bucket);
                fcShown++;
            }
            if (fcShown == 0)
                MelonLogger.Msg("[BetterSort]   FC样本:日志缓存中没有非AP的FC条目可对照");

            // AP 样本同样打印成就 config,用于区分 FC 与 AP 的达成位
            foreach (var r in recs)
            {
                var bucket = r.Dl - offset;
                if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;
                if (!logEntries.TryGetValue($"{r.Uid}-{bucket}", out var e)) continue;
                if (!e.IsAllPerfect) continue;
                MelonLogger.Msg($"[BetterSort]   AP样本(日志AP,acc={e.BestAccuracy:0.##}):uid={r.Uid} dl={r.Dl} evaluate={r.Evaluate} clear={r.Clear} combo={r.Combo} acc={r.AccRaw}");
                DumpAchievementConfigFor(r.Uid, bucket);
                break;
            }

            // 非FC样本(打过分但没FC)作对照组
            var nfShown = 0;
            foreach (var r in recs)
            {
                if (nfShown >= 1) break;
                var bucket = r.Dl - offset;
                if (bucket < 0 || bucket > (int)DifficultyBucket.Danmaku) continue;
                if (!logEntries.TryGetValue($"{r.Uid}-{bucket}", out var e)) continue;
                if (e.IsFullCombo || e.BestAccuracy is null) continue; // 对照组:打过分但没FC
                MelonLogger.Msg($"[BetterSort]   非FC样本(日志无FC,acc={e.BestAccuracy:0.##}):uid={r.Uid} dl={r.Dl} evaluate={r.Evaluate} clear={r.Clear} combo={r.Combo} acc={r.AccRaw}");
                DumpAchievementConfigFor(r.Uid, bucket);
                nfShown++;
            }

            // 成就表侦查:m_CompleteAchiDic(uid → 已达成成就uid列表)可能含 FC/AP 成就
            try
            {
                var mgr = Il2CppAssets.Scripts.Helpers.MusicTagHelper.s_AdditionalConditionsMgr;
                // 不能用 ?.:同上
                var achi = mgr == null ? null : mgr.m_CompleteAchiDic;
                if (achi != null && achi.Count > 0)
                {
                    var n = 0;
                    foreach (var kv in achi)
                    {
                        var items = kv.Value;
                        var joined = items == null ? "<null>" : string.Join(",", Enumerable.Range(0, items.Count).Select(idx => items[idx]));
                        MelonLogger.Msg($"[BetterSort]   成就样本:uid={kv.Key} count={items?.Count ?? -1} [{joined}]");
                        if (++n >= 2) break;
                    }
                }
                else
                {
                    MelonLogger.Msg("[BetterSort]   成就样本:m_CompleteAchiDic 为空/不可用");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Msg($"[BetterSort]   成就样本读取失败:{ex.Message}");
            }

            MelonLogger.Msg($"[BetterSort] 运行时成绩源校验:难度offset={offset}({offsetEvidence});达成率刻度×{scale:0}({scaleEvidence});合并 {runtimeCount} 条(日志 {logEntries.Count} 条)");
        }
        catch { /* 诊断日志失败不影响功能 */ }
    }
}
