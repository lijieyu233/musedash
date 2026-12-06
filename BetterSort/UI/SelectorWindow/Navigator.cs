using System.Collections.Generic;
using BetterSort.Patches;
using BetterSort.Sort;
using Il2Cpp;
using Il2CppAssets.Scripts.Database;
using Il2CppAssets.Scripts.PeroTools.Nice.Components;
using Il2CppAssets.Scripts.UI.Panels;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// 玩家在选歌器窗口里点击曲目后,把窗口里已排好序的列表写回游戏的
/// <c>m_StageShowMusicUids</c>,并滚动游戏的 FancyScrollView 到目标曲目。
/// <para>
/// v0.4.2 起不再反射猜字段/方法名——以下成员已在游戏的 interop 投影程序集中
/// 确认（反编译 MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll）:
/// </para>
/// <list type="bullet">
///   <item><c>PnlStage.musicFancyScrollView</c> —— 游戏 FancyScrollView 实例</item>
///   <item><c>PnlStage.ChangeMusic(int)</c> —— 游戏原生选中入口(玩家点歌走同一条路径,
///         联动 m_CurSelectedMusicInfo/m_CurSelectedMusicIdx/详情面板/试听)</item>
///   <item><c>FancyScrollView.selectItemIndex</c> —— 当前选中数据索引(int 属性,兜底直写)</item>
///   <item><c>FancyScrollView.ScrollToDataIndex(int dataIndex, float duration, bool timeRelToDis = true, int dirTendFlag = 0)</c>
///         —— 官方"滚动到第 N 项"API</item>
/// </list>
/// <para>
/// 注意:游戏 FSV 的 position 语义是"数据索引位"(0..count-1),不是 0–1 归一化;
/// 旧版把归一化位置传给 ScrollTo/UpdatePosition 会滚到完全错误的地方。
/// </para>
/// </summary>
internal static class Navigator
{
    // 滚动动画时长(秒)。timeRelToDis=false 表示固定时长,不随距离缩放
    // (跳 600 首外的地方如果按距离缩放会滚很久)。
    private const float ScrollDurationSeconds = 0.25f;

    private static PnlStage? _cachedPnlStage;

    /// <summary>
    /// 把 <paramref name="sortedSongs"/> 写回 <c>m_StageShowMusicUids</c>(保持 Random 在末尾),
    /// 然后让 PnlStage 重画,并让游戏选中并滚动到 <paramref name="target"/> 所在索引。
    /// <para>返回 true = 列表写回成功且目标已定位;调用方据此取消冗余的下一帧重排。</para>
    /// </summary>
    public static bool JumpTo(IList<SongInfo> sortedSongs, SongInfo target)
    {
        if (sortedSongs == null || sortedSongs.Count == 0 || target == null) return false;

        try
        {
            var mgr = MusicTagManager.instance;
            if (mgr == null) { MelonLogger.Warning("[BetterSort] Navigator: MusicTagManager.instance 为空"); return false; }
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) { MelonLogger.Warning("[BetterSort] Navigator: m_DbMusicTag 为空"); return false; }
            var showUids = dbm.m_StageShowMusicUids;
            if (showUids == null) { MelonLogger.Warning("[BetterSort] Navigator: m_StageShowMusicUids 为空"); return false; }
            var allMusicInfo = dbm.m_AllMusicInfo;
            if (allMusicInfo == null) { MelonLogger.Warning("[BetterSort] Navigator: m_AllMusicInfo 为空"); return false; }

            // 1. 把窗口已排好的 SongInfo 拍平成 UID 列表
            var orderedUidsRaw = new List<string>(sortedSongs.Count);
            foreach (var s in sortedSongs) orderedUidsRaw.Add(s.Uid);

            // v0.6.33(P1 审查#4):窗口数据源是"开窗瞬间的 m_StageShowMusicUids"快照;
            // 窗口开着期间游戏侧列表可能已重建(异步新曲解锁/DLC 入库/键盘切筛选)。
            // 无条件整体写回会把游戏刚筛掉/新筛出的成员回滚成开窗快照——被筛掉的歌
            // 重新出现且可进入游玩。写回前先与当前列表求交集(保持窗口顺序):
            //   - 少量过期条目(已不在当前列表)直接丢弃;
            //   - 过期超过半数 → 快照整体过期,放弃写回(官方列表不动,只打日志)。
            // 当前列表里有、窗口快照里没有的新条目由 ApplySortedList 的 leftovers 兜底保留。
            var currentSet = new HashSet<string>();
            for (var i = 0; i < showUids.Count; i++)
            {
                var u = showUids[i];
                if (!string.IsNullOrEmpty(u)) currentSet.Add(u);
            }
            var orderedUids = new List<string>(orderedUidsRaw.Count);
            var staleCount = 0;
            foreach (var u in orderedUidsRaw)
            {
                if (currentSet.Contains(u)) orderedUids.Add(u);
                else staleCount++;
            }
            if (orderedUids.Count == 0 || staleCount * 2 > orderedUidsRaw.Count)
            {
                MelonLogger.Warning(
                    $"[BetterSort] Navigator: 窗口快照过期({staleCount}/{orderedUidsRaw.Count} 首已不在当前游戏列表),放弃覆盖写回(官方列表保持不变)");
                return false;
            }

            // 2. 从当前游戏列表里抓 Random 占位条目,按顺序追加到末尾
            var randomUids = new List<string>();
            var seenUids = new HashSet<string>(orderedUids);
            for (var i = 0; i < showUids.Count; i++)
            {
                var uid = showUids[i];
                if (string.IsNullOrEmpty(uid)) continue;
                if (seenUids.Contains(uid)) continue;
                if (!allMusicInfo.TryGetValue(uid, out var info) || info == null) { randomUids.Add(uid); continue; }
                if (SortPatch.IsRandomSong(info, uid)) randomUids.Add(uid);
            }

            // 3. 通过 SortPatch.ApplySortedList 写回游戏列表(它内部做 snapshot+swap 容错)
            var highlightIdx = SortPatch.ApplySortedList(orderedUids, randomUids, target.Uid);
            if (highlightIdx < 0)
            {
                MelonLogger.Warning($"[BetterSort] Navigator: 未在写入后的列表里找到目标 UID={target.Uid}");
                return false;
            }

            // 4. 让游戏选中 + 滚动到目标曲目
            var pnl = GetPnlStage();
            bool selected = pnl != null && TrySelectFsvAt(pnl, highlightIdx);
            if (selected)
            {
                MelonLogger.Msg($"[BetterSort] Navigator: 跳转到 '{target.Name}' (idx={highlightIdx}/{showUids.Count})");
            }
            else
            {
                MelonLogger.Msg($"[BetterSort] Navigator: 列表已写入目标位置={highlightIdx} (选中联动暂不可用,玩家可手动选)");
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[BetterSort] Navigator.JumpTo 失败:{ex.Message}\n{ex.StackTrace}");
            return false;
        }
    }

    /// <summary>
    /// 让游戏选中并滚动到 <paramref name="targetIndex"/>。
    /// <para>
    /// 选中走游戏原生 <c>PnlStage.ChangeMusic</c>——玩家在游戏列表里点歌走的就是这条
    /// 路径,联动 <c>m_CurSelectedMusicInfo</c>/<c>m_CurSelectedMusicIdx</c>/详情面板/试听/FSV
    /// 选中。旧版只直写 <c>fsv.selectItemIndex</c>:改的是 FSV 视觉层,游戏权威选中还是
    /// 跳转前的旧歌——之后任何一次 FSV 重画(<c>RefreshMusicFSV</c> 重建会重置滚动位置,
    /// 见 ViewportReanchor 的同类记录)或按旧选中的恢复流程,都会把选中/视口拉回旧歌,
    /// 这就是"窗口里点歌跳转失败"的根因。ChangeMusic 失败才兜底直写索引。
    /// </para>
    /// 滚动走官方 <c>ScrollToDataIndex</c>;任一步失败只降级不抛出。
    /// </summary>
    private static bool TrySelectFsvAt(PnlStage pnl, int targetIndex)
    {
        var fsv = pnl.musicFancyScrollView;
        if (fsv == null)
        {
            MelonLogger.Msg("[BetterSort] Navigator: PnlStage.musicFancyScrollView 为空,跳过选中/滚动");
            return false;
        }

        var selected = false;
        try
        {
            pnl.ChangeMusic(targetIndex);
            selected = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] Navigator: ChangeMusic 失败:{ex.Message}");
            try
            {
                fsv.selectItemIndex = targetIndex;
                selected = true;
            }
            catch (Exception ex2)
            {
                MelonLogger.Warning($"[BetterSort] Navigator: 设置 selectItemIndex 失败:{ex2.Message}");
            }
        }

        try
        {
            fsv.ScrollToDataIndex(targetIndex, ScrollDurationSeconds, false);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] Navigator: ScrollToDataIndex 失败:{ex.Message}");
        }

        return selected;
    }

    private static PnlStage? GetPnlStage()
    {
        if (_cachedPnlStage == null)
        {
            _cachedPnlStage = UnityEngine.Object.FindObjectOfType<PnlStage>();
        }
        return _cachedPnlStage;
    }

    public static void InvalidatePnlCache()
    {
        _cachedPnlStage = null;
    }
}
