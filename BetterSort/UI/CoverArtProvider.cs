using Il2Cpp;
using Il2CppAssets.Scripts.PeroTools.Nice.Components;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// 曲绘来源(评估结论的"方案 A"):借用游戏选曲 FSV 已渲染 cell 上的现成 sprite。
/// <para>
/// 路径:<c>PnlStage.musicFancyScrollView.m_Cells</c>(Dictionary&lt;index, OnFancyScrollViewCellUpdate&gt;,
/// 每个已创建的 cell 一个)→ <c>OnFancyScrollViewCellUpdate.GetDataIndex()</c> 拿数据索引
/// → <c>m_StageShowMusicUids[index]</c> 拿 uid;同一个 Event 组件所在 GameObject 上
/// 挂着 <see cref="MusicStageCell"/>,<c>m_StageImg.sprite</c> 即该 cell 当前渲染的曲绘。
/// 零网络、零资源管理,与游戏显示完全一致。
/// </para>
/// <para>
/// 局限:只覆盖游戏已创建 cell 的索引范围(可视区 ± 缓存);列表外的歌拿不到,
/// 调用方要容忍 null 并显示占位。
/// </para>
/// <para>
/// 扫描结果缓存 0.5 秒(FindObjectsStyle 逐字典遍历每次都做太浪费);列表滚动中
/// cell 复用换内容,缓存过期自然刷新。
/// </para>
/// </summary>
internal static class CoverArtProvider
{
    private static Dictionary<string, Sprite>? _map;
    private static double _capturedAt = -10;

    private const double CacheSeconds = 0.5;

    /// <summary>给定 uid 返回游戏已渲染的曲绘 sprite;拿不到返回 null。
/// force=true 跳过 0.5 秒缓存立即重扫(hover 首次命中未缓存歌时用,让水印尽快出图)。</summary>
    public static Sprite? TryGetSprite(string uid, bool force = false)
    {
        if (string.IsNullOrEmpty(uid)) return null;
        try
        {
            var now = Environment.TickCount64 / 1000.0;
            if (force || _map == null || now - _capturedAt > CacheSeconds)
            {
                _map = Capture();
                _capturedAt = now;
            }
            return _map.TryGetValue(uid, out var sp) ? sp : null;
        }
        catch
        {
            // 扫描失败(FSV 未就绪/场景切换瞬间)按无图处理
            return null;
        }
    }

    private static Dictionary<string, Sprite> Capture()
    {
        var map = new Dictionary<string, Sprite>(StringComparer.Ordinal);

        var stage = StageVisibility.Stage;
        // 不能用 ?.:Il2Cpp 对象销毁后是 fake-null,?. 的托管判空绕过 Unity 语义
        if (stage == null) return map;
        var fsv = stage.musicFancyScrollView;
        if (fsv == null) return map;
        var cells = fsv.m_Cells;
        if (cells == null || cells.Count == 0) return map;

        var mgr = MusicTagManager.instance;
        if (mgr == null) return map;
        var dbm = mgr.m_DbMusicTag;
        if (dbm == null) return map;
        var uids = dbm.m_StageShowMusicUids;
        if (uids == null) return map;

        foreach (var kvp in cells)
        {
            try
            {
                var evt = kvp.Value;
                // 不能用 ?.:同上,Event 组件可能是 fake-null
                if (evt == null) continue;

                // 数据索引 → uid(Random 占位行跳过)
                var idx = evt.GetDataIndex();
                if (idx < 0 || idx >= uids.Count) continue;
                var uid = uids[idx];
                if (string.IsNullOrEmpty(uid) || uid.IndexOf("random", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                // 同一个 GameObject 上的 MusicStageCell 持有当前渲染的曲绘
                var go = evt.gameObject;
                if (go == null) continue;
                var cell = go.GetComponent<MusicStageCell>();
                if (cell == null) continue;
                var img = cell.m_StageImg;
                if (img == null) continue;
                var sp = img.sprite;
                if (sp == null) continue;
                map[uid] = sp;
            }
            catch
            {
                // 单个 cell 异常(销毁中/字段失效)不影响其它 cell
            }
        }
        return map;
    }
}
