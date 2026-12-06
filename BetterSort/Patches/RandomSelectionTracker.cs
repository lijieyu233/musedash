using System.Collections.Generic;
using System.Reflection;
using BetterSort.UI;
using HarmonyLib;
using Il2CppAssets.Scripts.UI.Panels;
using UnityEngine;

namespace BetterSort.Patches;

/// <summary>
/// 随机选中状态跟踪:游戏选中随机占位("?"卡)时会走 <c>PnlStage.PlayRandomMusic</c>,
/// 选中任何真实歌曲走 <c>ChangeMusic</c>/<c>ChangeFinalMusic</c>。
/// <para>
/// 之前靠 FSV.selectItemIndex 反查 uid 判随机,但游戏选中随机卡时 selectItemIndex
/// 常常停留在上一首真实歌曲上,检测不到(随机曲信息窗仍显示的根因)。
/// hook 游戏自己的方法是最可靠的信号。
/// </para>
/// <para>
/// H5 修复:不用 <c>[HarmonyPatch(typeof(PnlStage), nameof(...))]</c>——IL2CPP 上同名
/// 方法有重载时 nameof 会触发 AmbiguousMatchException,整个 mod 加载失败。改用
/// TargetMethods() 显式枚举同名所有方法,逐个挂同一个 Postfix,通过 Harmony 注入的
/// <c>__originalMethod</c> 参数按方法名分发;新签名/重载出现时自动 hook 上,不需要
/// 重新发 mod。
/// </para>
/// <para>
/// v0.6.28 顺带 hook <c>PnlStage.RefreshMusicFSV</c>(FSV 全量重画入口):记录最近一次
/// 重画的发生帧 + 当时的列表版本,供 <see cref="SortPatch.TickFsvRefresh"/> 去重——
/// 进/出详情页的官方重建管线自带一次重画,本 mod 的 overlay 不再同帧再强制一份。
/// </para>
/// </summary>
[HarmonyPatch]
internal static class RandomSelectionTracker
{
    /// <summary>当前选中的是否为随机占位卡。SongInfoPanel 读取。</summary>
    public static bool RandomSelected { get; private set; }

    /// <summary>最近一次 PnlStage.RefreshMusicFSV 完成所在的帧;-1 = 尚未发生过。</summary>
    internal static int LastFsvRefreshFrame = -1;

    /// <summary>最近一次 FSV 重画时 SortPatch 的列表版本(判断重画内容是否是当前列表)。</summary>
    internal static int LastFsvRefreshedListVersion = -1;

    /// <summary>
    /// 最近一次游戏侧选中变更(ChangeMusic/ChangeFinalMusic/PlayRandomMusic)的帧。
    /// ViewportReanchor 用它判断"武装之后玩家/游戏是否已经自己导航过"——有就放弃
    /// 视口修正,以游戏状态为准。
    /// </summary>
    internal static int LastSelectionChangeFrame = -1;

    /// <summary>强制清零(场景切换等显式重置位用)。</summary>
    public static void ForceReset(string reason)
    {
        if (RandomSelected)
            MelonLogger.Msg($"[BetterSort] RandomSelection 重置:{reason}");
        RandomSelected = false;
        LastFsvRefreshFrame = -1;
        LastFsvRefreshedListVersion = -1;
        LastSelectionChangeFrame = -1;
    }

    private static IEnumerable<MethodBase> TargetMethods()
    {
        var t = typeof(PnlStage);
        // 同名方法全枚举,任何参数签名/返回值都会被覆盖。
        // 回调内通过 __originalMethod.Name 区分,所有同名方法都挂同一个 Postfix。
        var names = new[] { "PlayRandomMusic", "ChangeMusic", "ChangeFinalMusic", "ShowPnlStage", "RefreshMusicFSV" };
        foreach (var name in names)
        {
            foreach (var m in AccessTools.GetDeclaredMethods(t))
            {
                if (m.Name == name) yield return m;
            }
        }
    }

    [HarmonyPostfix]
    private static void Postfix(MethodBase __originalMethod)
    {
        // 按原方法名分发状态:
        // - PlayRandomMusic → true(玩家选了随机占位卡)
        // - ChangeMusic / ChangeFinalMusic → false(玩家选了真实歌曲)
        // - ShowPnlStage → false(从详情页返回选曲列表,兜底复位)
        // - RefreshMusicFSV → 记录重画帧 + 列表版本(SortPatch.TickFsvRefresh 去重用)
        switch (__originalMethod.Name)
        {
            case "PlayRandomMusic":
                RandomSelected = true;
                LastSelectionChangeFrame = Time.frameCount;
                break;
            case "ChangeMusic":
            case "ChangeFinalMusic":
                RandomSelected = false;
                LastSelectionChangeFrame = Time.frameCount;
                break;
            case "ShowPnlStage":
                RandomSelected = false;
                break;
            case "RefreshMusicFSV":
                LastFsvRefreshFrame = Time.frameCount;
                LastFsvRefreshedListVersion = SortPatch.ListVersion;
                break;
        }
    }
}
