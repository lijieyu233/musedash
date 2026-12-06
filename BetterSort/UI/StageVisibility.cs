using Il2Cpp;
using Il2CppAssets.Scripts.UI.Panels;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// 检测"选歌列表界面"当前是否可见,供所有选歌界面 UI(入口按钮/难度选项/信息窗)共用。
/// <para>
/// 旧版(v0.3.2~v0.4.8)用"按了 Space/Enter 就当进入详情页"的按键猜测,玩家在主菜单按
/// 回车进选歌界面时会误判,按钮创建当帧就被隐藏(=右下角按钮丢失 bug)。
/// 现在直接读游戏面板状态:
/// </para>
/// <list type="bullet">
///   <item><see cref="PnlStage"/> —— 选歌列表面板,activeInHierarchy = 在选歌界面</item>
///   <item><see cref="PnlPreparation"/> —— 选歌详情/准备页(选难度+开始),active = 详情页打开</item>
/// </list>
/// 面板实例按场景缓存(切场景失效重找);找不到的(如主菜单场景)打上标记避免每帧重找。
/// </summary>
internal static class StageVisibility
{
    private static PnlStage? _pnlStage;
    private static PnlPreparation? _pnlPreparation;
    private static bool _scannedCurrentScene;

    /// <summary>选歌列表可见 = PnlStage 激活且 PnlPreparation(详情页)未打开。</summary>
    public static bool IsSongListVisible { get; private set; }

    /// <summary>缓存的 PnlStage 实例(可能为 null:不在选歌场景)。InfoWindow 复用,免得再 FindObjectOfType。</summary>
    public static PnlStage? Stage => _pnlStage;

    /// <summary>每帧调用(Main.OnUpdate)。全部走缓存字段,只有切场景后第一帧做查找。</summary>
    public static void Tick()
    {
        if (!_scannedCurrentScene)
        {
            _pnlStage = FindIncludingInactive<PnlStage>();
            _pnlPreparation = FindIncludingInactive<PnlPreparation>();
            // 无论找没找到都算扫过:没找到说明本场景没有这些面板,不必每帧重试;
            // 切场景时由 ResetScene 重新开放扫描。
            _scannedCurrentScene = true;
        }

        try
        {
            // 不能用 ?.:Il2Cpp 对象销毁后是 fake-null,?. 的托管判空绕过 Unity 语义
            var stage = _pnlStage;
            var stageActive = stage != null && stage.gameObject != null && stage.gameObject.activeInHierarchy;

            var prep = _pnlPreparation;
            var prepActive = prep != null && prep.gameObject != null && prep.gameObject.activeInHierarchy;

            // 关键信号:详情页(选难度+开始)打开时 PnlStage 本体不一定被 SetActive(false)
            // (v0.6.0 实测:详情页开着时 mod UI 仍然显示),但选歌列表的
            // musicFancyScrollView 会隐藏/停用——用它的 activeInHierarchy 判"列表可见"。
            var fsvVisible = true;
            if (stageActive && !prepActive)
            {
                var fsv = stage != null ? stage.musicFancyScrollView : null;
                if (fsv != null)
                {
                    var go = fsv.gameObject;
                    fsvVisible = go != null && go.activeInHierarchy;
                }
            }

            IsSongListVisible = stageActive && !prepActive && fsvVisible;
        }
        catch
        {
            // 面板对象在场景切换瞬间可能已被销毁,下一帧 fake-null 重判;
            // 这里保守地认为不可见,等 ResetScene 重扫
            IsSongListVisible = false;
        }
    }

    /// <summary>切场景后调用,重置缓存让下一帧重新扫描面板。</summary>
    public static void ResetScene()
    {
        _pnlStage = null;
        _pnlPreparation = null;
        _scannedCurrentScene = false;
        IsSongListVisible = false;
        // 同步清掉 SortPatch 自己的 PnlStage 缓存:打完歌回选曲时老实例被销毁,
        // 残留 fake-null 会让 ForcePnlStageRefresh 在新场景首帧拿不到新实例、
        // 退回 SetDirty,玩家多看一帧默认排序。与 Navigator.InvalidatePnlCache 同思路。
        Patches.SortPatch.InvalidateCachedPnlStage();
        // M18 修复:RandomSelected 也必须清。
        // 玩家切走时(进详情页回选曲、从主菜单来回选曲)若 FSV 残留 true,
        // 信息窗第一帧会以"随机曲隐藏态"显示。
        // 之前只在 Cleanup 调 ForceReset;ResetScene 路径漏了。
        Patches.RandomSelectionTracker.ForceReset("ResetScene");
    }

    public static void Cleanup() { ResetScene(); Patches.RandomSelectionTracker.ForceReset("SceneCleanup"); }

    /// <summary>
    /// FindObjectOfType 默认只找激活对象——PnlPreparation 平时是隐藏的,必须带
    /// includeInactive 才能扫到。泛型重载在部分 Unity 版本不存在,反射探测,
    /// 失败回退 Resources.FindObjectsOfTypeAll(会带出 prefab 资产,按"在已加载场景里"过滤)。
    /// </summary>
    private static T? FindIncludingInactive<T>() where T : UnityEngine.Object
    {
        try
        {
            var method = typeof(UnityEngine.Object).GetMethod("FindObjectOfType", new[] { typeof(bool) });
            if (method != null)
            {
                var generic = method.MakeGenericMethod(typeof(T));
                return generic.Invoke(null, new object[] { true }) as T;
            }
        }
        catch
        {
            // 反射失败走下面的兜底
        }

        try
        {
            var all = Resources.FindObjectsOfTypeAll<T>();
            foreach (var obj in all)
            {
                if (obj == null) continue;
                try
                {
                    // T 只约束到 UnityEngine.Object,gameObject 要经 Component 拿
                    if (obj is not Component comp) continue;
                    var go = comp.gameObject;
                    if (go != null && go.scene.IsValid() && go.scene.isLoaded) return obj;
                }
                catch { /* 单个对象异常不影响其它候选 */ }
            }
        }
        catch { /* 本场景没有该类型 */ }

        return null;
    }
}
