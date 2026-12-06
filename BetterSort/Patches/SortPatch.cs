using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using BetterSort.Data;
using BetterSort.Sort;
using BetterSort.UI;
using HarmonyLib;
using Il2Cpp;
using Il2CppAssets.Scripts.Database;
using Il2CppAssets.Scripts.UI.Panels;
using UnityEngine;

namespace BetterSort.Patches;

/// <summary>
/// 核心排序 hook:拦截 Muse Dash 筛选歌曲列表的方法,
/// 在它返回前对结果做"BetterSort 叠加层":排序(右下角排序按钮条)。
/// <para>
/// v0.6.9 修正 hook 覆盖面:只挂 <c>RefreshStageMusicInfoByDiffAndCondition</c> 时,
/// 玩家切曲包/风格标签走的是外层 <c>RefreshStageDisplayMusics</c> 的其它重载,
/// 我们之前排好的顺序留在列表里,"默认"在新筛选下失效。现在挂:
/// <list type="bullet">
///   <item><c>RefreshStageMusicInfoByDiffAndCondition</c> —— 等级/难度筛选重建</item>
///   <item><c>RefreshStageDisplayMusics</c> 的全部 3 个重载 —— 标签切换/指定 uid 集重建</item>
/// </list>
/// 外层重载内部会再调内层,Postfix 同帧会跑两次:用 _lastOverlayFrame 去重
/// (内层先跑:快照的是排序前的官方顺序;外层看到同帧已处理就跳过)。
/// </para>
/// </summary>
[HarmonyPatch]
internal static class SortPatch
{
    private static int _fireCount;

    private static PnlStage? _cachedPnlStage;

    // 最近一次官方重建时的原始顺序快照:点"默认"时恢复它。
    // Postfix 在排序前抓取;Default 模式不排序,列表保持官方顺序,快照与列表一致。
    private static List<string>? _officialOrder;

    // 同帧防重入(见类注释:外层重载会内联触发内层 patch)
    private static int _lastOverlayFrame = -1;
    // _lastOverlayFrame 那一帧我们写出的列表内容(排序输出):同帧去重用它区分
    // "嵌套外层看到自己排好的输出"(跳过)与"同帧第二次独立重建"(必须重新排序)。
    // v0.6.33 重写(审查 P1#5):旧版用"内容 != 官方快照"判独立重建,把"同帧切标签
    // +改等级筛选产生的全新内容"也误判成嵌套 → 整轮不排序,官方顺序残留到下次重建,
    // 且官方快照过期连"恢复默认"一起失效。
    private static List<string>? _lastFrameOutput;

    // 审计 MEDIUM 修复:IL2CPP 调用的空 catch 会吞掉版本升级后的签名漂移。
    // 共享节流:每个会话最多告警 3 次,不影响容错但升级时能发现。
    private static int _il2cppWarnCount;

    // ── SongInfo 构建缓存(v0.6.28 性能)─────────────────────────────
    // ApplyStageOverlay / SelectorWindow.CaptureAndSort / SongInfoPanel.EnsureB50
    // 每次都对全曲库(700+ 首)逐首 BuildSongInfo:每首 ~15 次 IL2CPP interop 属性读
    // (name/author/5×levelDesigner/bpm/albumJsonIndex/5×callBackDifficulty,每次读都
    // 跨托管边界且字符串要 marshal)+ 若干带锁字典查询 + 字符串分配。游戏在进/出详情页
    // 等转场时会反复重建列表,每次全量重建的单帧尖峰(实测可感卡顿)主要来自这里。
    // 曲库静态字段(name/等级/谱师/BPM/曲包)整个会话不变,可变输入只有成绩/定数/
    // 排名/曲包名/筛选状态——由数据层在内容真正变化时调 InvalidateSongCache 整体失效
    // (见各 Repository 的"变更信号"调用点),失效前同 uid 直接复用上次构建结果。
    // 线程安全:构建只在主线程;失效可能来自线程池(HTTP 续延),字典引用整体换/清
    // 是原子操作,最坏情况是丢一轮缓存条目(下帧重建),无撕裂风险。

    // key=uid;受 (_filterCtx) 约束(等级筛选范围/是否跟随筛选桶变化时整体失效)
    private static Dictionary<string, SongInfo>? _filterSongCache;
    private static (int Lo, int Hi, bool UseFilter) _filterCtx = (-1, -1, false);
    // key=(uid, 0基难度);SongInfoPanel.EnsureB50 的锁定档构建用
    private static Dictionary<(string, int), SongInfo>? _bucketSongCache;

    // 随机占位曲分类缓存:IsRandomSong 要读 info.name/info.bpm(interop 字符串
    // marshal,每首每次重建都做太浪费),而"这个 uid 是不是随机占位"整个会话不变。
    // info==null 的查询不缓存(m_AllMusicInfo 未就绪时是暂态,缓存会把真歌永久误判)。
    private static readonly HashSet<string> _knownRealUids = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _knownRandomUids = new(StringComparer.Ordinal);

    /// <summary>
    /// SongInfo 构建缓存整体失效。数据层内容变化时调用(成绩/定数/排名/曲包名),
    /// 下一次全量重建只对真正受影响的条目付出构建成本。
    /// </summary>
    internal static void InvalidateSongCache()
    {
        _filterSongCache = null;
        _bucketSongCache = null;
    }

    /// <summary>
    /// 带缓存的随机占位判定:已分类过的 uid 直接查表,新 uid 才走
    /// <see cref="IsRandomSong"/>(读 name/bpm 的 interop 字符串 marshal)。
    /// info 为 null 时按随机处理但不缓存(见字段注释)。
    /// </summary>
    internal static bool IsRandomSongCached(MusicInfo? info, string uid)
    {
        if (_knownRealUids.Contains(uid)) return false;
        if (_knownRandomUids.Contains(uid)) return true;
        if (info == null) return true;
        if (IsRandomSong(info, uid))
        {
            _knownRandomUids.Add(uid);
            return true;
        }
        _knownRealUids.Add(uid);
        return false;
    }

    /// <summary>吞异常处的节流警告(仅前 3 次,避免刷屏)。</summary>
    internal static void WarnSwallowed(string where, Exception ex)
    {
        if (System.Threading.Interlocked.Increment(ref _il2cppWarnCount) > 3) return;
        MelonLogger.Warning($"[BetterSort] IL2CPP 调用异常(#{_il2cppWarnCount},后续同类静默): {ex.GetType().Name}:{ex.Message}");
    }

    /// <summary>官方重建列表的全部入口(内层管道 + 外层伞方法的所有重载)。</summary>
    private static IEnumerable<MethodBase> TargetMethods()
    {
        // v0.6.33(审查 P2 防御):本方法抛任何异常都会打断 MelonLoader 的注解补丁
        // 流程 → 整个 mod(含 RandomSelectionTracker)全部补丁失效。所以每个解析
        // 步骤单独容错,先收集到列表再返回(迭代器不能在 try/catch 里 yield)。
        var targets = new List<MethodBase>();
        var t = typeof(MusicTagManager);

        // 内层 RefreshStageMusicInfoByDiffAndCondition:按名枚举全部重载——
        // AccessTools.Method(type, name) 不带参数类型在出现同名重载时抛
        // AmbiguousMatchException(RandomSelectionTracker.cs 记录过同类事故);
        // 多挂重载无害,同帧去重按帧工作。
        try
        {
            var innerAttached = false;
            foreach (var m in AccessTools.GetDeclaredMethods(t))
            {
                if (m == null || m.Name != nameof(MusicTagManager.RefreshStageMusicInfoByDiffAndCondition)) continue;
                targets.Add(m);
                innerAttached = true;
            }
            if (!innerAttached)
                MelonLogger.Warning("[BetterSort] SortPatch:内层筛选方法缺失(游戏更新?),等级/标签筛选重建不排序");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SortPatch:枚举内层方法失败:{ex.Message}");
        }

        // 外层 3 个 RefreshStageDisplayMusics 重载:按参数类型精确解析,缺失时告警跳过
        foreach (var (name, types) in new (string Name, Type[]? Types)[]
        {
            (nameof(MusicTagManager.RefreshStageDisplayMusics), new[] { typeof(int) }),
            (nameof(MusicTagManager.RefreshStageDisplayMusics), new[] { typeof(Il2CppSystem.Collections.Generic.List<string>), typeof(bool) }),
            (nameof(MusicTagManager.RefreshStageDisplayMusics), new[] { typeof(Il2CppSystem.Collections.Generic.List<string>), typeof(int), typeof(bool) }),
        })
        {
            try
            {
                var m = AccessTools.Method(t, name, types);
                if (m != null)
                {
                    targets.Add(m);
                }
                else
                {
                    MelonLogger.Warning("[BetterSort] SortPatch:RefreshStageDisplayMusics 某重载缺失(游戏更新?),跳过该 hook");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[BetterSort] SortPatch:解析 {name} 重载失败:{ex.Message}");
            }
        }

        return targets;
    }

    [HarmonyPostfix]
    private static void Postfix(MusicTagManager __instance)
    {
        try
        {
            var dbm = __instance.m_DbMusicTag;
            if (dbm == null) return;
            var showUids = dbm.m_StageShowMusicUids;
            if (showUids == null || showUids.Count == 0) return;

            // 同帧防重入:外层重载内部触发的内层 postfix 已处理过,跳过
            // (否则外层会把"排序后的顺序"当官方顺序写进快照,污染"默认"的恢复基线)。
            // 判定:当前列表 == 本帧我们写出的排序输出 → 内层已排序的嵌套外层,跳过;
            // 内容不同 → 同帧的第二次独立官方重建(全新内容),必须重新叠加排序。
            if (_lastOverlayFrame == Time.frameCount && ListMatches(_lastFrameOutput, showUids)) return;

            var mode = SettingManager.SortMode;

            // 先抓官方原始顺序(排序前),供"默认"恢复
            _officialOrder = new List<string>(showUids.Count);
            for (var i = 0; i < showUids.Count; i++) _officialOrder.Add(showUids[i]);

            _lastOverlayFrame = Time.frameCount;
            _lastFrameOutput = null; // 本帧输出待 ApplyStageOverlay 回填;Default 模式保持 null

            // 默认排序 = 不排序,列表保持官方顺序
            if (mode == SortMode.Default) return;

            // 计数器在 ApplyStageOverlay 之前递增(审计 L4 修复:否则首次排序抛异常后
            // _fireCount 停在 0,"首次触发"诊断每次都重打,误导排查)
            var n = Interlocked.Increment(ref _fireCount);
            ApplyStageOverlay(__instance, mode);
            if (n == 1)
            {
                MelonLogger.Msg("[BetterSort] 排序 patch 首次触发,hook 链正常");
                DumpUidsForDiagnostics(__instance);
            }
            // 诊断(v0.6.11 排查"进详情页后变 ↑"):每 20 次打一条当前生效的模式/方向,
            // 若日志里出现 ascending=true 而玩家没点过 ↑,说明升序标志被外部改写
            else if (n % 20 == 0)
            {
                MelonLogger.Msg($"[BetterSort] 排序触发 #{n}: {mode} {(SettingManager.SortAscending ? "↑" : "↓")}");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[BetterSort] SortPatch 失败：{ex.Message}\n{ex.StackTrace}");
        }
    }

    /// <summary>managed 期望内容与当前游戏列表逐项一致(同帧去重的嵌套判定)。</summary>
    private static bool ListMatches(List<string>? expected, Il2CppSystem.Collections.Generic.List<string> showUids)
    {
        if (expected == null || expected.Count != showUids.Count) return false;
        for (var i = 0; i < expected.Count; i++)
        {
            if (showUids[i] != expected[i]) return false;
        }
        return true;
    }

    /// <summary>
    /// 对当前游戏列表原地重排(不调官方重建!)。排序按钮/热键触发。
    /// <para>
    /// v0.6.2 关键修正:之前用 <c>RefreshStageDisplayMusics(-1)</c> 触发官方重建,
    /// 但 tagIndex=-1 会把玩家当前的标签/等级筛选重置掉(实测:10-11 级筛选 314 首
    /// 排序后变 124 首且混入 7/8 级)。列表成员永远由游戏管理——官方筛选管道
    /// 重建时本 Postfix 自动叠加排序;模式切换时只需要对现有列表重排。
    /// </para>
    /// <para>Default 模式:恢复最近一次官方顺序快照(如果有)。</para>
    /// </summary>
    public static void ReapplySortNow()
    {
        var mgr = MusicTagManager.instance;
        if (mgr == null) return;

        if (SettingManager.SortMode == SortMode.Default)
        {
            RestoreOfficialOrder(mgr);
            return;
        }
        ApplyStageOverlay(mgr, SettingManager.SortMode);
    }

    /// <summary>把列表恢复成最近一次官方重建的顺序(点"默认"用)。快照不存在/长度不符时跳过。</summary>
    private static void RestoreOfficialOrder(MusicTagManager mgr)
    {
        try
        {
            var dbm = mgr.m_DbMusicTag;
            // 与项目 fake-null 惯例一致(审计 L3)
            if (dbm == null) return;
            var showUids = dbm.m_StageShowMusicUids;
            var snapshot = _officialOrder;
            if (showUids == null || snapshot == null || snapshot.Count != showUids.Count) return;

            // v0.6.28:已是官方顺序(没排过/重复恢复)时纯 no-op,跳过写回+重画
            var alreadyOfficial = true;
            for (var i = 0; i < snapshot.Count; i++)
            {
                if (showUids[i] == snapshot[i]) continue;
                alreadyOfficial = false;
                break;
            }
            if (alreadyOfficial) return;

            // snapshot+swap:失败时原列表完好
            var backup = new List<string>(showUids.Count);
            for (var i = 0; i < showUids.Count; i++) backup.Add(showUids[i]);
            try
            {
                showUids.Clear();
                foreach (var u in snapshot) showUids.Add(u);
            }
            catch
            {
                showUids.Clear();
                foreach (var u in backup) showUids.Add(u);
                throw;
            }
            _listVersion++;
            RequestFsvRefresh();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 恢复默认顺序失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 把传入的 <paramref name="orderedUids"/>(已排序)写回游戏的
    /// <c>m_StageShowMusicUids</c>,保持 Random 占位条目在末尾,并触发 PnlStage 同步重画。
    /// 由 SelectorWindow.Navigator 在玩家点歌时调用。
    /// </summary>
    /// <param name="orderedUids">窗口里最终排序后的非 Random UID 列表。</param>
    /// <param name="randomUidsToKeep">当前游戏列表里的 Random 占位 UID,会按顺序追加到末尾。</param>
    /// <returns>写入后,目标 UID 在新列表里的索引(用于 FSV.ScrollTo)。失败时返回 -1。</returns>
    public static int ApplySortedList(IList<string> orderedUids, IList<string> randomUidsToKeep, string? highlightUid = null)
    {
        try
        {
            var mgr = MusicTagManager.instance;
            if (mgr == null) return -1;
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) return -1;

            var showUids = dbm.m_StageShowMusicUids;
            if (showUids == null) return -1;

            // 装配:已排好的 + Random 占位
            var newList = new List<string>(orderedUids.Count + randomUidsToKeep.Count);
            newList.AddRange(orderedUids);
            newList.AddRange(randomUidsToKeep);

            // 兜底:如果玩家在窗口里看不到某些歌(被游戏筛掉),
            // 这部分不能丢,把没出现在 orderedUids 里的"原列表非 Random 项"补在 Random 前面。
            var orderedSet = new HashSet<string>(orderedUids);
            var randomSet = new HashSet<string>(randomUidsToKeep);
            var leftovers = new List<string>();
            for (var i = 0; i < showUids.Count; i++)
            {
                var uid = showUids[i];
                if (string.IsNullOrEmpty(uid)) continue;
                if (orderedSet.Contains(uid)) continue;
                if (randomSet.Contains(uid)) continue;
                leftovers.Add(uid);
            }
            if (leftovers.Count > 0)
            {
                // 把 leftovers 插到 Random 之前
                newList.InsertRange(orderedUids.Count, leftovers);
            }

            // snapshot + swap:失败时原列表完好
            var snapshot = new List<string>(showUids.Count);
            for (var i = 0; i < showUids.Count; i++) snapshot.Add(showUids[i]);
            try
            {
                showUids.Clear();
                foreach (var u in newList) showUids.Add(u);
            }
            catch
            {
                showUids.Clear();
                foreach (var u in snapshot) showUids.Add(u);
                throw;
            }

            // Navigator 点击跳转是直接用户动作:保持同步重画,后续 ScrollToDataIndex
            // 依赖 FSV 已按新列表就绪(数据索引映射正确)。帧版本随之推进,
            // 同帧稍后的 TickFsvRefresh 会因版本一致自动去重。
            _listVersion++;
            ForcePnlStageRefresh();

            // 找到高亮 UID 的新索引,供 FSV.ScrollTo 用
            int highlightIdx = -1;
            if (!string.IsNullOrEmpty(highlightUid))
            {
                for (var i = 0; i < showUids.Count; i++)
                {
                    if (showUids[i] == highlightUid) { highlightIdx = i; break; }
                }
            }
            return highlightIdx;
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[BetterSort] SortPatch.ApplySortedList 失败:{ex.Message}");
            return -1;
        }
    }

    /// <summary>
    /// BetterSort 叠加层:对官方重建好的 m_StageShowMusicUids 按当前 SortMode 排序。
    /// **只重排、不删减**——列表成员(等级/标签筛选)永远由游戏管理;Random 占位固定末尾。
    /// </summary>
    private static void ApplyStageOverlay(MusicTagManager mgr, SortMode mode)
    {
        var dbm = mgr.m_DbMusicTag;
        if (dbm == null) return;

        var showUids = dbm.m_StageShowMusicUids;
        if (showUids == null || showUids.Count <= 1) return;

        var allMusicInfo = dbm.m_AllMusicInfo;
        if (allMusicInfo == null) return;

        // 行内难度展示用:读玩家等级筛选范围(只影响显示哪个难度的定数/成绩,
        // 不影响列表成员——列表成员是官方筛选结果,永远不删减)
        var globalLevelLo = 0;
        var globalLevelHi = 99;
        if (SettingManager.UseFilterBucket)
        {
            GetLevelRange(dbm, out globalLevelLo, out globalLevelHi);
            DumpFilterDiagnostics(dbm);
        }

        // 把真实歌曲和 Random（占位）拆开——Random 不参与排序，固定到末尾。
        // 随机判定走分类缓存(见 IsRandomSongCached):已见过的 uid 不再读 name/bpm。
        var regular = new List<SongInfo>(showUids.Count);
        var randomUids = new List<string>();
        var selectedUid = (string?)null; // 重排前的选中曲:排序后要重新定位(v0.6.11 修"进详情页进错歌")
        for (var i = 0; i < showUids.Count; i++)
        {
            var uid = showUids[i];
            if (string.IsNullOrEmpty(uid))
            {
                // v0.6.33(审查 P2 防御):空 uid 条目原样保留(归入尾部的 Random 区)——
                // 旧版 continue 会把它从写回列表里删掉,违反"只重排、不删减"不变量:
                // 列表被悄悄缩减、索引域整体位移,且 isNoOp 计数恒不等(转场缓存优化失效)。
                // 当前版本游戏未见空项,此分支纯防御。
                randomUids.Add(uid!);
                continue;
            }

            if (!allMusicInfo.TryGetValue(uid, out var info) || info == null || IsRandomSongCached(info, uid))
            {
                randomUids.Add(uid);
                continue;
            }

            regular.Add(BuildSongInfo(uid, info, globalLevelLo, globalLevelHi));
        }
        try
        {
            // FSV 当前选中索引(进入详情页时游戏靠它进歌):重排会改变索引,
            // 先记 uid,写回后按新索引重新聚焦,否则进的不是刚才选的歌。
            // v0.6.30:优先取 m_CurSelectedMusicInfo(uid 基,游戏的权威选中)——
            // 重建管线里 FSV 索引可能是官方顺序的暂态值,直接信它会把"错的歌"
            // 当成选中曲跟过去;FSV 索引只做读不到字段时的兜底。
            var dbSel = dbm.m_CurSelectedMusicInfo;
            if (dbSel != null && !string.IsNullOrEmpty(dbSel.uid))
            {
                selectedUid = dbSel.uid;
            }
            else
            {
                var stage = StageVisibility.Stage;
                var fsv = stage != null ? stage.musicFancyScrollView : null;
                if (fsv != null)
                {
                    var selIdx = fsv.selectItemIndex;
                    if (selIdx >= 0 && selIdx < showUids.Count)
                    {
                        var sel = showUids[selIdx];
                        if (!string.IsNullOrEmpty(sel)) selectedUid = sel;
                    }
                }
            }
        }
        catch (Exception ex) { WarnSwallowed("选中索引读取(FSV)", ex); }

        SortEngine.ApplySort(regular, mode, SettingManager.SortAscending);

        // v0.6.28 卡顿修复:排序后顺序与列表现状逐项一致时,写回+重画整个跳过。
        // 游戏转场(进/出详情页、关侧边栏后的延迟同步、重复选同一模式)会反复触发
        // 重建管线,此时列表已经是我们排好的顺序——旧版仍会 Clear/Add 写回一遍并强制
        // RefreshMusicFSV 全量重画,这份同帧重复渲染是转场卡顿的直接来源之一。
        // (列表成员/顺序都没变,跳过在语义上是纯 no-op。)
        // v0.6.33:no-op 判定的读取循环顺带收集当前列表内容作为本帧排序输出——
        // 同帧嵌套的外层 postfix 靠它判定"已经是排序输出"而跳过(见 Postfix)。
        var isNoOp = showUids.Count == regular.Count + randomUids.Count;
        // 不匹配时 writtenOutput 内容作废(isNoOp=false 后不会再消费它);
        // 保持非 null 让编译器完成流分析(第二段循环里不再需要判空)
        var writtenOutput = isNoOp ? new List<string>(showUids.Count) : null;
        if (isNoOp)
        {
            for (var i = 0; i < regular.Count; i++)
            {
                var su = showUids[i];
                if (su != regular[i].Uid) { isNoOp = false; break; }
                writtenOutput!.Add(su);
            }
        }
        if (isNoOp)
        {
            for (var j = 0; j < randomUids.Count; j++)
            {
                var su = showUids[regular.Count + j];
                if (su != randomUids[j]) { isNoOp = false; break; }
                writtenOutput!.Add(su);
            }
        }
        if (isNoOp)
        {
            _lastFrameOutput = writtenOutput;
            return;
        }

        // snapshot+swap：失败时原列表完好,UI 不会看到残缺列表
        var snapshot = new List<string>(regular.Count + randomUids.Count);
        for (var i = 0; i < showUids.Count; i++) snapshot.Add(showUids[i]);
        try
        {
            showUids.Clear();
            foreach (var s in regular) showUids.Add(s.Uid);
            foreach (var u in randomUids) showUids.Add(u);
        }
        catch (Exception ex)
        {
            // snapshot+swap 兜底:失败回滚原列表(避免 UI 看到残缺列表);
            // rethrow 之前告警——silent catch 会让 IL2CPP 字段漂移在版本升级时静默失效
            SortPatch.WarnSwallowed("ApplyStageOverlay snapshot 写入", ex);
            showUids.Clear();
            foreach (var u in snapshot) showUids.Add(u);
            throw;
        }
        // 记录本帧写出的排序输出(同帧嵌套去重依据,见 Postfix)
        var output = new List<string>(regular.Count + randomUids.Count);
        foreach (var s in regular) output.Add(s.Uid);
        output.AddRange(randomUids);
        _lastFrameOutput = output;
        _listVersion++;

        // 选中曲重定位:按 uid 找新索引,把 FSV 选中跟过去(v0.6.11)。
        // 只设 selectItemIndex,不调 ScrollToDataIndex——后者会打断 Navigator
        // 刚启动的 0.25s 滚动动画(行点击"不跳转"的根因);选中属性本身就能
        // 让游戏联动光标/详情。索引没变时完全不动。
        //
        // v0.6.32:不再同步 dbm.m_CurSelectedMusicIdx(v0.6.31 曾在这里写入排序后的
        // 新索引,已回退)。实测该字段在进战斗时被战斗侧逻辑(Euterpe 的
        // ElfinCreate.OnBattleStart hook)按自己的索引域消费:写入显示列表索引后,
        // "map slot 3"的战斗 8/8 必现 NullReferenceException,slot 4 的 0/3 触发;
        // 而本 mod 早期版本(只重排列表、从不同步该字段)上百局从无此错。
        // 排序后若游戏的按索引恢复落错歌,由 ViewportReanchor 按 uid 核对 +
        // 原生 ChangeMusic 回正兜底,不需要在这里改游戏的状态。
        if (selectedUid != null)
        {
            try
            {
                var stage = StageVisibility.Stage;
                var fsv = stage != null ? stage.musicFancyScrollView : null;
                if (fsv != null)
                {
                    var cur = fsv.selectItemIndex;
                    // 选中曲已在当前索引:只跳过下面的重定位循环,**不能整体 return**——
                    // 旧版在这里 return 会连方法尾部的 RequestFsvRefresh 一起跳过,
                    // 列表已重排而 FSV 不重画(选中行排序前后位置恰好相同时,
                    // 玩家点可见的第 N 行会进到另一首歌)
                    if (cur < 0 || cur >= showUids.Count || showUids[cur] != selectedUid)
                    {
                        for (var i = 0; i < showUids.Count; i++)
                        {
                            if (showUids[i] != selectedUid) continue;
                            fsv.selectItemIndex = i;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) { WarnSwallowed("选中曲重定位(FSV)", ex); }
        }

        // 重画请求推迟到帧末(TickFsvRefresh):官方重建管线在 Postfix 之后多半
        // 还会自带一次 RefreshMusicFSV,旧版这里再同步强制一次 = 同帧双份全量重画
        // (转场卡顿来源之一)。TickFsvRefresh 会对比游戏已重画的列表版本,只补缺席的一次。
        RequestFsvRefresh();
    }

    // ── FSV 重画去重(v0.6.28;v0.6.29 修去重窗口)──────────────────
    // _listVersion:本 mod 每次写 m_StageShowMusicUids 后自增;
    // RandomSelectionTracker hook 的 PnlStage.RefreshMusicFSV postfix 会记录
    // "游戏(或我们)最近一次重画发生帧 + 当时列表版本"。帧末补刷时若发现
    // 请求发出之后已有过当前版本的重画,直接跳过——进/出详情页的转场里
    // "官方重建自带重画 + 本 mod 强制重画"两份全量重画就此合并为一份。
    // 窗口按"请求帧"起算而非同帧,原因见 TickFsvRefresh 注释。

    /// <summary>m_StageShowMusicUids 每次被本 mod 写入后自增(仅主线程)。</summary>
    private static int _listVersion;

    /// <summary>当前列表写入版本(RandomSelectionTracker 记录 FSV 重画时快照用)。</summary>
    internal static int ListVersion => _listVersion;

    /// <summary>帧末待补刷标记。RequestFsvRefresh 置位,TickFsvRefresh 消费。</summary>
    private static bool _pendingFsvRefresh;

    /// <summary>待补刷请求的发出帧。去重窗口起点:游戏管线在本请求之后用当前版本
    /// 重画过就不再补(见 TickFsvRefresh——v0.6.28 旧版只比对"同一帧",而
    /// MelonLoader 的 OnUpdate 每帧都跑在游戏脚本之前,同帧条件永远不成立,
    /// 补刷总是落到游戏自己的重画+选中定位之后一帧,把打完歌回选曲时
    /// 游戏刚恢复的滚动位置打飞)。</summary>
    private static int _pendingFsvRefreshFrame = -1;

    /// <summary>请求在本帧稍后重画 PnlStage FSV(见 TickFsvRefresh 的去重说明)。</summary>
    private static void RequestFsvRefresh()
    {
        _pendingFsvRefresh = true;
        _pendingFsvRefreshFrame = Time.frameCount;
    }

    /// <summary>
    /// Main.OnUpdate 每帧调用:消费待补刷请求。游戏管线在请求发出之后已用当前版本
    /// 列表重画过 FSV 时跳过(避免多余的全量重画);否则在渲染前补一次,
    /// 时序上等价于旧版的同步强制重画(Update 阶段都在本帧渲染之前)。
    /// <para>
    /// 去重必须从"请求帧"起算而不是要求与消费同帧:MelonLoader 的 OnUpdate 每帧
    /// 先于游戏脚本执行,Postfix 在帧 N 的游戏阶段置位请求时,本帧的 Tick 早已跑过,
    /// 消费最早发生在帧 N+1——按同帧比对去重永远不命中,补刷会落在游戏自己的
    /// 重画与选中/滚动定位之后,把打完歌回选曲时游戏刚恢复的视口位置打飞。
    /// </para>
    /// </summary>
    internal static void TickFsvRefresh()
    {
        if (!_pendingFsvRefresh) return;
        _pendingFsvRefresh = false;
        var requestedFrame = _pendingFsvRefreshFrame;
        _pendingFsvRefreshFrame = -1;
        if (RandomSelectionTracker.LastFsvRefreshedListVersion == _listVersion &&
            RandomSelectionTracker.LastFsvRefreshFrame >= requestedFrame)
        {
            return; // 请求发出后已有当前版本的重画,补刷是纯重复
        }
        ForcePnlStageRefresh();
    }

    /// <summary>
    /// 强制 PnlStage 立刻重画,而不是等下次 Update。
    /// <para>
    /// <c>PnlStage.SetDirty()</c> 只是设 dirty flag,下一帧才真刷新——中间窗口期
    /// PnlStage 自己可能再读一次 m_StageShowMusicUids 渲染老顺序,造成"曲绘名字对不上"。
    /// </para>
    /// <para>
    /// <c>RefreshMusicFSV()</c> 在游戏源码里是 private,但 Il2CppInterop 投影程序集
    /// 把所有成员都生成为 public(见 artifacts/pnlstage.cs),可以直接调用——
    /// 它正是"重读 m_StageShowMusicUids 重画 FancyScrollView"的同步刷新入口。
    /// 注意:反射查找时若只给 NonPublic 标志会永远找不到(投影里它是 public),
    /// 旧版就因此一直静默回退到 SetDirty。这里直接调用,失败再回退 SetDirty。
    /// </para>
    /// </summary>
    public static void ForcePnlStageRefresh()
    {
        try
        {
            // 1. 拿到 PnlStage 实例（单例,不会太多）。
            //    UnityEngine.Object 重载过 == null,场景切换后旧实例判定为 null,会自动重找。
            if (_cachedPnlStage == null)
            {
                _cachedPnlStage = UnityEngine.Object.FindObjectOfType<PnlStage>();
                if (_cachedPnlStage == null)
                {
                    // 选曲场景还没就绪,走 SetDirty 兜底
                    Il2CppAssets.Scripts.UI.Panels.PnlStage.SetDirty();
                    return;
                }
            }

            // 2. 直接调用 RefreshMusicFSV（立刻重读列表 + 重画）
            _cachedPnlStage.RefreshMusicFSV();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] ForcePnlStageRefresh 失败：{ex.Message}");
            // 容错：回退到 SetDirty
            try { Il2CppAssets.Scripts.UI.Panels.PnlStage.SetDirty(); } catch (Exception ex2) { WarnSwallowed("SetDirty 回退", ex2); }
        }
    }

    /// <summary>
    /// 场景切换后清理 PnlStage 缓存。理由:
    /// <para>打完歌回选曲场景时,老 <c>PnlStage</c> 实例被 Unity 销毁,
    /// 留下来的引用是 fake-null(变量非 null 但 UnityEngine.Object 重载的
    /// <c>==</c> 返回 true)。下一个 <see cref="ForcePnlStageRefresh"/> 会重新
    /// FindObjectOfType 找到新实例——但若新场景首帧 PnlStage 还未 Awake,
    /// 找不到 → 走 <c>SetDirty</c> 兜底,玩家多看一帧默认排序(体感"排序丢了")。
    /// </para>
    /// <para>提前在 <see cref="StageVisibility.ResetScene"/> 里清掉缓存,
    /// 让 <c>FindObjectOfType</c> 在排序真正需要时才走,避免假空引用干扰判断。
    /// 与 <see cref="UI.Navigator.InvalidatePnlCache"/> 同思路,只是缓存持有者不同。
    /// </para>
    /// </summary>
    internal static void InvalidateCachedPnlStage()
    {
        _cachedPnlStage = null;
        // v0.6.28:帧末 FSV 补刷请求一并作废——触发请求时的 PnlStage 已随场景销毁,
        // 补刷没有意义;新场景的排序由 RequestGameListSortOnNextFrame 状态机重新驱动。
        _pendingFsvRefresh = false;
        _pendingFsvRefreshFrame = -1;
    }

    /// <summary>
    /// 第一次 patch 触发时打印 m_StageShowMusicUids 内容,用于排查 Random 的实际 UID 模式。
    /// 看日志:每行 "  [i] uid='{uid}' name='{name}' bpm='{bpm}'"
    /// </summary>
    private static void DumpUidsForDiagnostics(MusicTagManager mgr)
    {
        try
        {
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) return;
            var showUids = dbm.m_StageShowMusicUids;
            var all = dbm.m_AllMusicInfo;
            if (showUids == null) return;

            MelonLogger.Msg($"[BetterSort] 诊断: m_StageShowMusicUids.Count={showUids.Count}");

            var max = System.Math.Min(showUids.Count, 30);
            for (var i = 0; i < max; i++)
            {
                var uid = showUids[i] ?? "<null>";
                string name = "<no info>";
                string bpm = "";
                if (all != null && all.TryGetValue(uid, out var info) && info != null)
                {
                    name = info.name ?? "<null>";
                    bpm = info.bpm ?? "<null>";
                }
                MelonLogger.Msg($"[BetterSort]   [{i}] uid='{uid}' name='{name}' bpm='{bpm}'");
            }
            if (showUids.Count > max)
            {
                MelonLogger.Msg($"[BetterSort]   ... ({showUids.Count - max} more)");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] DumpUidsForDiagnostics 失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 从 DBMusicTag 解析玩家当前的等级筛选状态(v0.4.6 修正):
    /// <list type="bullet">
    /// <item><c>m_DifficultyLevel</c> = 等级筛选范围 "Lv.x~y",<b>0 基存储</b>
    ///       (运行时实测:界面 "Lv.11~10" 时字段值 [9,10]),本方法换算回 1 基展示值。</item>
    /// <item><c>m_SelectedDiffTglIndex</c> —— 实测界面为"全部"时值=3,与难度筛选对不上,
    ///       应该是"当前歌曲面板上最后点选的难度"(0 基),<b>不是</b>难度筛选锁。
    ///       v0.5 起难度筛选由 mod 自己的左下角难度选项承担(见 <see cref="DifficultyChips"/>),
    ///       游戏该字段只留诊断。</item>
    /// </list>
    /// </summary>
    internal static void GetLevelRange(DBMusicTag dbm, out int lo, out int hi)
    {
        var r = dbm.m_DifficultyLevel;
        // 0 基存储 → +1 换算成展示等级;只夹下限防脏数据——上限不夹 13:
        // 高于 13 级的谱面(未来曲包)会被 lv > hi 剔除,"桶跟随"漏档
        lo = System.Math.Clamp(System.Math.Min(r.x, r.y) + 1, 1, 99);
        hi = System.Math.Clamp(System.Math.Max(r.x, r.y) + 1, 1, 99);
    }

    /// <summary>筛选状态诊断(每会话最多 2 次,验证字段语义用)。</summary>
    internal static void DumpFilterDiagnostics(DBMusicTag dbm)
    {
        if (_filterDiagCount >= 2) return;
        _filterDiagCount++;
        try
        {
            GetLevelRange(dbm, out var lo, out var hi);
            MelonLogger.Msg(
                $"[BetterSort] 筛选状态:raw(diffTgl={dbm.m_SelectedDiffTglIndex}, level=[{dbm.m_DifficultyLevel.x},{dbm.m_DifficultyLevel.y}]) " +
                $"→ 等级范围=[{lo},{hi}](1 基),难度按\"范围内最佳成绩档\"选取");
        }
        catch { /* 诊断失败不影响功能 */ }
    }

    private static int _filterDiagCount;

    /// <summary>MusicInfo 里某难度桶的官方等级(无该难度 chart 时 ≤0)。</summary>
    internal static int LevelOf(MusicInfo info, DifficultyBucket bucket) => bucket switch
    {
        DifficultyBucket.Easy     => info.callBackDifficulty1,
        DifficultyBucket.Hard     => info.callBackDifficulty2,
        DifficultyBucket.Master   => info.callBackDifficulty3,
        DifficultyBucket.Hidden   => info.callBackDifficulty4,
        DifficultyBucket.Danmaku  => info.callBackDifficulty5,
        _ => -1,
    };

    /// <summary>判断这一条是不是"随机歌曲"占位条目。
    /// <para>
    /// 依据（按可靠度排序）:
    /// </para>
    /// <list type="number">
    ///   <item>allMusicInfo 查不到（游戏把 Random 按钮的占位 uid 追加到列表尾,见
    ///         MusicTagManager.AddRandomButton,它不是真实歌曲）</item>
    ///   <item>uid 含 "random"</item>
    ///   <item>name 为空/空白</item>
    ///   <item>名字恰好是占位名（"随机"/"Random"）且 BPM 为空——两个条件同时满足才判定,
    ///         避免误杀名字里碰巧带 "Random"、BPM 正常的真实歌曲（旧版只用 contains,
    ///         会把这些歌从窗口里整个丢掉）</item>
    /// </list>
    /// </summary>
    internal static bool IsRandomSong(MusicInfo info, string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return true;
        if (string.IsNullOrWhiteSpace(info.name)) return true;

        var name = info.name.Trim();
        var bpmMissing = string.IsNullOrWhiteSpace(info.bpm);
        var nameIsPlaceholder =
            name.Equals("随机", StringComparison.Ordinal) ||
            name.Equals("Random", StringComparison.OrdinalIgnoreCase) ||
            // v0.6.5:部分语言的随机占位名就是 "?"(半/全角),BPM 缺失时与真实曲名不冲突
            ((name.Equals("?", StringComparison.Ordinal) ||
              name.Equals("？", StringComparison.Ordinal)) && bpmMissing);

        // v0.6.33(审查 P2 防御):uid 含 "random" 不再单条定案(与名字判定 v0.6.5
        // 同类误杀问题)——补佐证条件(名字占位/空白 或 BPM 缺失)。游戏占位条目
        // (AddRandomButton)的名字是"随机"/"Random"/"?"且 BPM 为空,双条件不漏判;
        // 未来曲包 uid 碰巧含 "random"、名字 BPM 齐全的真实歌曲不再被误钉列表尾。
        if (uid.IndexOf("random", StringComparison.OrdinalIgnoreCase) >= 0 &&
            (nameIsPlaceholder || bpmMissing))
            return true;

        return nameIsPlaceholder && bpmMissing;
    }

    /// <summary>
    /// 信息窗专用:构建**锁定难度档**的 SongInfo——不参与排序,只用于展示。
    /// 选中的难度没有谱面时返回"空"行(等级 -1、无成绩、无定数),面板显示一排 "—"。
    /// <para>带 (uid,bucket) 记忆化(见 _bucketSongCache 注释);EnsureB50 的分帧
    /// 全库扫描在缓存命中时只剩字典查询,档位切换/成绩刷新后的重算不再有构建尖峰。</para>
    /// </summary>
    internal static SongInfo BuildSongInfoForBucket(string uid, MusicInfo info, DifficultyBucket bucket)
    {
        var key = (uid, (int)bucket);
        var cache = _bucketSongCache ??= new Dictionary<(string, int), SongInfo>(2048);
        if (cache.TryGetValue(key, out var cached)) return cached;
        var song = BuildSongInfoForBucketCore(uid, info, bucket);
        cache[key] = song;
        return song;
    }

    private static SongInfo BuildSongInfoForBucketCore(string uid, MusicInfo info, DifficultyBucket bucket)
    {
        var hasChart = LevelOf(info, bucket) > 0;
        var score = hasChart ? ScoreRepository.GetBest(uid, bucket) : new ScoreRecord();
        var level = hasChart ? LevelOf(info, bucket) : -1;

        var mdRating = hasChart ? DifficultyRepository.GetMdRating(uid, bucket) : 0f;
        var moeRating = hasChart ? DifficultyRepository.GetMoeRating(uid, bucket) : 0f;

        float mdScore = 0f, moeScore = 0f;
        if (hasChart && score.BestAccuracy is { } accPct)
        {
            var a = System.Math.Clamp(accPct / 100f, 0f, 1f);
            var perf = (a - a * a + a * a * a * a);
            if (mdRating > 0) mdScore = perf * mdRating;
            if (moeRating > 0) moeScore = perf * moeRating;
        }

        var lb = hasChart ? LeaderboardRankOf(uid, bucket) : null;
        return new SongInfo
        {
            Uid = uid,
            Name = info.name ?? string.Empty,
            Author = info.author ?? string.Empty,
            LevelDesigner = LevelDesignerOf(info, bucket),
            PackUid = info.albumJsonIndex,
            PackName = PackRepository.GetName(info.albumJsonIndex),
            Bucket = bucket,
            Level = level,
            Bpm = ParseBpm(info.bpm),
            MdRating = mdRating,
            MoeRating = moeRating,
            MdScore = mdScore,
            MoeScore = moeScore,
            BestScore = score.BestScore,
            BestAccuracy = score.BestAccuracy,
            IsFullCombo = score.IsFullCombo,
            IsAllPerfect = score.IsAllPerfect,
            LeaderboardRank = lb,
        };
    }

    /// <summary>
    /// 排行榜名次(1 基;未知返回 null):moe 玩家接口(全量覆盖)优先,
    /// 运行时排名缓存(<see cref="RuntimeRankSource"/>)兜底。
    /// </summary>
    private static int? LeaderboardRankOf(string uid, DifficultyBucket bucket) =>
        MoeRankRepository.TryGetRank(uid, (int)bucket, out var moeRank)
            ? moeRank
            : LeaderboardRepository.GetRank(uid, bucket)?.Rank;

    /// <summary>某难度桶的谱师(levelDesigner1..5);该档无数据时回退共用 levelDesigner 字段。</summary>
    internal static string LevelDesignerOf(MusicInfo info, DifficultyBucket bucket) => bucket switch
    {
        DifficultyBucket.Easy    => FirstNonEmpty(info.levelDesigner1, info.levelDesigner),
        DifficultyBucket.Hard    => FirstNonEmpty(info.levelDesigner2, info.levelDesigner),
        DifficultyBucket.Master  => FirstNonEmpty(info.levelDesigner3, info.levelDesigner),
        DifficultyBucket.Hidden  => FirstNonEmpty(info.levelDesigner4, info.levelDesigner),
        DifficultyBucket.Danmaku => FirstNonEmpty(info.levelDesigner5, info.levelDesigner),
        _ => string.Empty,
    };

    private static string FirstNonEmpty(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a : (b ?? string.Empty);

    /// <summary>
    /// 构建行数据 SongInfo(列内难度 = 筛选范围内最佳成绩的一档)。
    /// <para>带 uid 记忆化,受 (等级范围, UseFilterBucket) 上下文约束(见
    /// _filterSongCache 注释)——上下文变了(玩家改等级筛选)整体重建,数据层内容变了
    /// 由 InvalidateSongCache 整体失效。v0.6.28 前 ApplyStageOverlay/开窗每次全量重建
    /// 的 interop 读尖峰(进/出详情页卡顿主因)由此消除。</para>
    /// </summary>
    internal static SongInfo BuildSongInfo(string uid, MusicInfo info, int levelLo, int levelHi)
    {
        // UseFilterBucket=false 时 lo/hi 不参与构建,归一成常量,避免无谓的缓存失效
        var ctx = SettingManager.UseFilterBucket ? (levelLo, levelHi, true) : (0, 0, false);
        if (ctx != _filterCtx)
        {
            _filterSongCache = null;
            _filterCtx = ctx;
        }
        var cache = _filterSongCache ??= new Dictionary<string, SongInfo>(2048);
        if (cache.TryGetValue(uid, out var cached)) return cached;
        var song = BuildSongInfoCore(uid, info, levelLo, levelHi);
        cache[uid] = song;
        return song;
    }

    private static SongInfo BuildSongInfoCore(string uid, MusicInfo info, int levelLo, int levelHi)
    {
        ScoreRecord score;
        DifficultyBucket bucket;
        if (SettingManager.UseFilterBucket)
        {
            // "桶跟随筛选":在该曲**等级落在筛选范围内**的难度里选最佳成绩的一档
            // (v0.4.6:等级范围来自 m_DifficultyLevel 的 0 基换算;v0.4.4 的"全难度最佳"
            //  会挑到达成率更高的低等级 chart,Lv.10~11 筛选下混入高手 7/8 级行)。
            // UseFilterBucket=false 保留旧语义:固定大触档。
            int bestBucket = -1;
            int fallbackBucket = -1;
            float bestAcc = float.MinValue;
            int bestScore = int.MinValue;
            for (var b = 0; b <= (int)DifficultyBucket.Danmaku; b++)
            {
                var lv = LevelOf(info, (DifficultyBucket)b);
                if (lv <= 0 || lv < levelLo || lv > levelHi) continue;
                // 候选里没成绩的取等级最高的一档展示(大触优先于高手,行内难度列
                // 始终是筛选范围内的 chart,未打就显示 "—" 而不是乱跳到低难度)
                fallbackBucket = b;
                var rec = ScoreRepository.GetBest(uid, (DifficultyBucket)b);
                var acc = rec.BestAccuracy ?? float.MinValue;
                var sc = rec.BestScore ?? int.MinValue;
                if (acc > bestAcc || (acc == bestAcc && sc > bestScore))
                {
                    bestAcc = acc;
                    bestScore = sc;
                    bestBucket = b;
                }
            }

            if (bestBucket >= 0)
            {
                score = ScoreRepository.GetBest(uid, (DifficultyBucket)bestBucket);
                bucket = (DifficultyBucket)bestBucket;
            }
            else if (fallbackBucket >= 0)
            {
                // 范围内全是没打过的难度:展示等级最高的候选档,成绩留空
                score = new ScoreRecord();
                bucket = (DifficultyBucket)fallbackBucket;
            }
            else
            {
                // 等级范围字段异常(没有任何候选):退回全难度最佳
                (score, bucket) = ScoreRepository.GetBestAny(uid, DifficultyBucket.Master);
            }
        }
        else
        {
            bucket = DifficultyBucket.Master;
            score = ScoreRepository.GetBest(uid, bucket);
        }

        var bpm = ParseBpm(info.bpm);

        var level = LevelOf(info, bucket);

        var mdRating = DifficultyRepository.GetMdRating(uid, bucket);
        var moeRating = DifficultyRepository.GetMoeRating(uid, bucket);

        // "实际获得定数"(moe 站 Record Performance 公式):
        // (acc - acc² + acc⁴) × 定数,acc 为达成率小数(0~1)。
        // 已用 moe 站 player API 的总 rl 精确复现验证(误差 < 1e-4)。
        // AP(100%)时 = 定数本身。只要打过一个成绩(HasAccuracy)就算,
        // 0% 也是有效记录(perf(0)=0,显示 0.00);未打/无定数时为 0 → 显示 "—"。
        float mdScore = 0f, moeScore = 0f;
        if (score.BestAccuracy is { } accPct) // 有达成率记录即算(0% 也是有效记录,perf(0)=0)
        {
            var a = System.Math.Clamp(accPct / 100f, 0f, 1f);
            var perf = (a - a * a + a * a * a * a);
            if (mdRating > 0) mdScore = perf * mdRating;
            if (moeRating > 0) moeScore = perf * moeRating;
        }

        // 排行榜名次:moe 玩家接口(全量覆盖,含 999+ 名次)优先,运行时排名缓存
        // (TempRankDataManager/PnlRank,只覆盖本会话玩过/看过的歌)兜底。
        // 名次按 (曲目 UID, 0基难度) 查——榜单是曲目+难度粒度,
        // 不能按曲包键(同一曲包的歌会共享一个名次)。
        int? rank = LeaderboardRankOf(uid, bucket);

        return new SongInfo
        {
            Uid = uid,
            Name = info.name ?? string.Empty,
            Author = info.author ?? string.Empty,
            LevelDesigner = LevelDesignerOf(info, bucket),
            PackUid = info.albumJsonIndex,
            PackName = PackRepository.GetName(info.albumJsonIndex),
            Bucket = bucket,
            Level = level,
            Bpm = bpm,
            MdRating = mdRating,
            MoeRating = moeRating,
            MdScore = mdScore,
            MoeScore = moeScore,
            BestScore = score.BestScore,
            // 日志 result_acc 已经是百分比(0-100),不再 *100
            BestAccuracy = score.BestAccuracy,
            IsFullCombo = score.IsFullCombo,
            IsAllPerfect = score.IsAllPerfect,
            LeaderboardRank = rank,
        };
    }

    private static int ParseBpm(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        // v0.6.33(审查 P2):先归一再解析——全角波浪号(～)、全角数字(０-９)、
        // 首尾空白会让旧版静默归 0,BPM 排序把这类歌当"未知"排到尾段。
        var norm = raw.Trim();
        if (norm.IndexOf('～') >= 0 || ContainsFullwidthDigit(norm))
        {
            norm = string.Concat(norm.Select(NormalizeBpmChar));
        }
        if (norm.Contains('~'))
        {
            var parts = norm.Split('~');
            // 取首尾两段(容忍畸形的多余 '~'),各自 Trim
            var loStr = parts[0].Trim();
            var hiStr = parts[^1].Trim();
            if (int.TryParse(loStr, out var lo) &&
                int.TryParse(hiStr, out var hi))
            {
                if (hi < lo) (lo, hi) = (hi, lo);
                return (lo + hi) / 2;
            }
            return 0;
        }
        return int.TryParse(norm.Trim(), out var v) ? v : 0;
    }

    private static bool ContainsFullwidthDigit(string s)
    {
        foreach (var c in s)
            if (c >= '０' && c <= '９') return true;
        return false;
    }

    private static char NormalizeBpmChar(char c)
    {
        if (c == '～') return '~';
        if (c >= '０' && c <= '９') return (char)(c - 0xFEE0);
        return c;
    }
}
