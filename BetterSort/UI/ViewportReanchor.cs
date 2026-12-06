using Il2Cpp;
using Il2CppAssets.Scripts.Database;
using Il2CppAssets.Scripts.PeroTools.Nice.Components;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// 回选曲视口重锚定(v0.6.30 第二版):打完歌回到选曲界面后,把选中/视口对准刚打的那首歌。
/// <para>
/// 症状:打完歌回选曲,列表停在中部某处而不是刚打的曲子。根源是"排序改了列表顺序,
/// 而游戏的恢复不走 uid":
/// </para>
/// <list type="bullet">
///   <item><c>DBMusicTag</c> 里 <c>m_CurSelectedMusicInfo</c>(uid 基)与
///         <c>m_CurSelectedMusicIdx</c>(索引基)并存。排序让索引失效,游戏按旧索引
///         恢复就把选中/视口落到另一首歌上(旧索引在 283 首里恰在中部,体感"跑中间");
///         恢复流程还会把 <c>m_CurSelectedMusicInfo</c> 一并改写成错的歌——
///         所以锚点不能用"游戏当前选中",必须用<b>刚打的那首</b>
///         (<c>GlobalDataBase.dbBattleStage.selectedMusicInfo</c>,战斗场景持久)。</item>
///   <item>选中索引正确时视口仍可能在别处(FSV 重建重置滚动位置),因此除选中 uid 外
///         还要核对 <c>currentScrollPosition</c> 与目标索引的偏差。</item>
/// </list>
/// <para>
/// 流程:打完歌回选曲场景时武装(捕获战斗选中 uid);面板可见 + settle 后核对,
/// 错位则走游戏原生 <c>PnlStage.ChangeMusic</c>(联动信息面板/试听/索引字段)
/// + <c>ScrollToDataIndex</c> 拉回视口;最多重试 3 次覆盖"游戏很晚才恢复"的场景。
/// 修正之后若又发生选中变更(玩家开始导航),停止插手。
/// </para>
/// <para>
/// 第一版教训:用"武装后发生过选中变更就放弃"做防误伤——但游戏回选曲时<b>必然</b>
/// 调 ChangeMusic 恢复选中,守卫每次都拦截,重锚定从未生效(且静默无日志)。
/// 防误伤只应约束"我们自己修正之后"的变更。
/// </para>
/// </summary>
internal static class ViewportReanchor
{
    /// <summary>列表可见后再等的 settle 帧数(约 0.8s@60fps):让游戏完成自己的恢复与转场动画。</summary>
    private const int SettleFrames = 48;

    /// <summary>重试间隔帧数(约 0.5s):覆盖"游戏的恢复比我们的 settle 更晚"的场景。</summary>
    private const int RetryGapFrames = 30;

    /// <summary>总尝试次数(settle 一次 + 两次重试)。</summary>
    private const int MaxAttempts = 3;

    /// <summary>武装后的总时限(约 5s):列表一直没就绪/面板一直不可见就放弃。</summary>
    private const int MaxWaitFrames = 300;

    /// <summary>视口与选中索引的偏差阈值(数据索引单位,每行=1):超过视为视口脱锚。</summary>
    private const float ViewOffThreshold = 3.0f;

    /// <summary>回正滚动时长(秒):近瞬时,但避开 0 时长可能的除零路径。</summary>
    private const float SnapDuration = 0.05f;

    private static bool _armed;
    private static string? _battleUid;
    private static string? _battleName;
    private static int _armFrame;
    private static int _visibleFrame = -1;
    private static int _attemptsLeft;
    private static int _nextAttemptFrame;
    private static int _lastCorrectionFrame = -1;

    /// <summary>
    /// 进入选曲场景时武装。afterBattle=本次进场紧跟着一场战斗(刚打完歌),
    /// 只有这时才启用重锚定——其余进场(主菜单进入/冷启动)没有"刚打的歌"做锚点,
    /// 游戏自己恢复成什么样都算对。
    /// </summary>
    public static void Arm(bool afterBattle)
    {
        _visibleFrame = -1;
        _lastCorrectionFrame = -1;
        if (!afterBattle)
        {
            _armed = false;
            return;
        }

        string? uid = null, name = null;
        try
        {
            var sel = GlobalDataBase.dbBattleStage?.selectedMusicInfo;
            if (sel != null)
            {
                uid = sel.uid;
                name = sel.name;
            }
        }
        catch (Exception ex)
        {
            Patches.SortPatch.WarnSwallowed("视口重锚定读取战斗选中", ex);
        }

        if (string.IsNullOrEmpty(uid))
        {
            // 战斗选中读不到(异常/接口漂移):宁可不干预也别锚到错的歌
            _armed = false;
            return;
        }

        _armed = true;
        _battleUid = uid;
        _battleName = name;
        _armFrame = Time.frameCount;
        _attemptsLeft = MaxAttempts;
        _nextAttemptFrame = 0;
    }

    /// <summary>离开选曲场景时解除,避免在别的场景里空转到超时。</summary>
    public static void Disarm() => _armed = false;

    /// <summary>Main.OnUpdate 每帧调用。空闲帧开销一次 bool 判断。</summary>
    public static void Tick()
    {
        if (!_armed) return;
        var now = Time.frameCount;

        if (now - _armFrame > MaxWaitFrames)
        {
            _armed = false;
            MelonLogger.Warning("[BetterSort] 视口重锚定:等待超时(列表未就绪或选歌面板一直不可见),放弃");
            return;
        }

        if (!StageVisibility.IsSongListVisible)
        {
            _visibleFrame = -1; // 可见性中断(进详情页等)后重新起算 settle
            return;
        }
        if (_visibleFrame < 0)
        {
            _visibleFrame = now;
            return;
        }

        if (now < _nextAttemptFrame || now - _visibleFrame < SettleFrames) return;

        _nextAttemptFrame = now + RetryGapFrames;
        var evaluated = false;
        try
        {
            evaluated = TryReanchor();
        }
        catch (Exception ex)
        {
            Patches.SortPatch.WarnSwallowed("视口重锚定", ex);
            evaluated = true; // 异常按一次尝试计,避免同一路径每 0.5s 无限重刷
        }

        // v0.6.33(审查 P2#14):"还没就绪"(对象 fake-null / 列表未填)不算一次尝试——
        // 旧版在 Tick 里无条件先减次数,慢加载时 3 次机会在 settle 后约 1.8s 内被
        // 空转烧光然后静默 disarm,重锚定一次都没做(恰与类注释承诺的"覆盖游戏
        // 很晚才恢复"相反)。未就绪只走 6 帧短间隔轮询,总预算仍由 MaxWaitFrames 兜住。
        if (!evaluated)
        {
            _nextAttemptFrame = now + 6;
            return;
        }

        _attemptsLeft--;
        if (_attemptsLeft <= 0) _armed = false;
    }

    /// <summary>
    /// 核对选中/视口与战斗选中曲;错位则回正。每次尝试都打状态日志(下轮排查的地面真值)。
    /// 返回 false = 本次"还没就绪"(游戏对象未就绪/列表未填),不应消耗尝试次数。
    /// </summary>
    private static bool TryReanchor()
    {
        var now = Time.frameCount;
        var wantUid = _battleUid;

        // 我们修正之后又有选中变更:玩家已开始导航(或游戏做了别的恢复),停手
        if (_lastCorrectionFrame >= 0 &&
            Patches.RandomSelectionTracker.LastSelectionChangeFrame > _lastCorrectionFrame)
        {
            _armed = false;
            MelonLogger.Msg("[BetterSort] 视口重锚定:修正后发生了新的选中变更,停止插手");
            return true;
        }

        var stage = StageVisibility.Stage;
        // 不能用 ?.:Il2Cpp 对象销毁后是 fake-null,?. 的托管判空绕过 Unity 语义
        if (stage == null) return false;
        FancyScrollView? fsv = stage.musicFancyScrollView;
        if (fsv == null) return false;

        var mgr = MusicTagManager.instance;
        if (mgr == null) return false;
        var dbm = mgr.m_DbMusicTag;
        if (dbm == null) return false;

        var showUids = dbm.m_StageShowMusicUids;
        if (showUids == null || showUids.Count == 0) return false;

        var target = -1;
        for (var i = 0; i < showUids.Count; i++)
        {
            if (showUids[i] != wantUid) continue;
            target = i;
            break;
        }
        if (target < 0)
        {
            MelonLogger.Msg($"[BetterSort] 视口核对:战斗曲 '{_battleName}' 不在当前列表(筛选变了?),不干预");
            _armed = false;
            return true;
        }

        var selIdx = fsv.selectItemIndex;
        string? curUid = selIdx >= 0 && selIdx < showUids.Count ? showUids[selIdx] : null;
        var selOk = curUid == wantUid;

        float scrollPos = 0f;
        var scrollRead = false;
        try
        {
            scrollPos = fsv.currentScrollPosition;
            scrollRead = true;
        }
        catch (Exception ex) { Patches.SortPatch.WarnSwallowed("读 currentScrollPosition", ex); }
        var viewOk = !scrollRead || System.Math.Abs(scrollPos - target) <= ViewOffThreshold;

        if (selOk && viewOk)
        {
            MelonLogger.Msg(
                $"[BetterSort] 视口核对:一致(选中 '{curUid}' idx={selIdx},滚动位={(scrollRead ? scrollPos.ToString("F1") : "?")}),无需修正");
            _armed = false;
            return true;
        }

        // 走游戏原生选中路径(联动信息面板/试听/m_CurSelectedMusicIdx),失败退回直写索引
        try
        {
            stage.ChangeMusic(target);
        }
        catch (Exception ex)
        {
            Patches.SortPatch.WarnSwallowed("ChangeMusic 回正", ex);
            try { fsv.selectItemIndex = target; } catch (Exception ex2) { Patches.SortPatch.WarnSwallowed("selectItemIndex 回正", ex2); }
        }
        try
        {
            fsv.ScrollToDataIndex(target, SnapDuration, false);
        }
        catch (Exception ex)
        {
            Patches.SortPatch.WarnSwallowed("ScrollToDataIndex 回正", ex);
        }
        _lastCorrectionFrame = now;
        MelonLogger.Msg(
            $"[BetterSort] 视口重锚定: '{_battleName}' 回正到 idx {target}/{showUids.Count}" +
            $"(修正前 选中 idx={selIdx} uid={curUid ?? "<越界>"}{(selOk ? "" : "(选中错位)")}" +
            $"{(scrollRead ? $" 滚动位={scrollPos:F1}" : "")}{(viewOk ? "" : "(视口脱锚)")})");
        return true;
    }
}
