using System.Globalization;
using System.Reflection;
using Il2CppAssets.Scripts.Database;
using Il2CppAssets.Scripts.GameCore.HostComponent;
using Il2CppAssets.Scripts.GameCore.Interface;
using Il2CppAssets.Scripts.GameCore.Managers;
using Il2CppAssets.Scripts.PeroTools.Commons;
using Il2CppDYUnityLib;
using Il2CppFormulaBase;
using Il2CppGameLogic;
using UnityEngine;

namespace SegmentPractice;

internal static class InPlaceSeek
{
    private static readonly PropertyInfo[] Counters = typeof(TaskStageTarget).GetProperties()
        .Where(p => p.Name.StartsWith("m_", StringComparison.Ordinal) && p.PropertyType == typeof(int) && p.CanWrite).ToArray();

    internal readonly record struct HoldWindow(bool Air, double Start, double End, double LeadIn);

    internal static HoldWindow[] ReadHolds(StageBattleComponent stage)
    {
        var notes = stage.GetMusicData();
        if (notes == null) return Array.Empty<HoldWindow>();
        var tails = new Dictionary<(bool Air, double Tick), double>();
        var starts = new Dictionary<(bool Air, double Tick), double>();
        for (int i = 1; i < notes.Count; i++)
        {
            var note = notes[i];
            double tick = Number(note.tick);
            if (note.isLongPressStart)
                starts[(note.isAir, tick)] = Number(note.showTick);
            if (!note.isLongPressEnd && !note.isLongPressing) continue;
            // Sustain/tail notes carry the parent time even when endIndex on
            // the head is zero. Opposite lanes can have simultaneous heads.
            var parentTick = Number(note.longPressPTick);
            var child = GameGlobal.gGameMusicScene.GetObjCtrl(i)?.TryCast<Il2Cpp.LongPressController>();
            if (child?.m_PMusicData is { } parent && parent.isLongPressStart && parent.isAir == note.isAir)
                parentTick = Number(parent.tick);
            var key = (note.isAir, parentTick);
            if (tick < key.Item2) continue;
            double end = Number(note.missTick);
            if (!tails.TryGetValue(key, out var previous) || end > previous) tails[key] = end;
        }
        return tails.Select(pair => new HoldWindow(pair.Key.Air, pair.Key.Tick, pair.Value,
            Math.Max(0, Math.Min(pair.Key.Tick - 0.75,
                starts.GetValueOrDefault(pair.Key, pair.Key.Tick) - 0.05)))).ToArray();
    }

    internal static double FindSafeStart(HoldWindow[] holds, double audioSeconds, double offset)
    {
        double target = Math.Max(0, audioSeconds + offset);
        while (target > 0)
        {
            double earlier = target;
            foreach (var hold in holds)
                if (target >= hold.Start - 0.15 && target <= hold.End)
                    earlier = Math.Min(earlier, hold.LeadIn);
            if (earlier >= target) break;
            target = earlier;
        }
        return Math.Min(audioSeconds, Math.Max(0, target - offset));
    }

    internal static void ReleaseOrphanedEffects(HoldWindow[] holds, double time)
    {
        var enemy = BattleEnemyManager.instance;
        if (!enemy.isAirPressing && !enemy.isGroundPressing) return;
        var input = GameGlobal.gGameTouchPlay;
        foreach (bool air in BothLanes)
        {
            if (!(air ? enemy.isAirPressing : enemy.isGroundPressing) || input.PressCount(air) != 0) continue;
            if (holds.Any(h => h.Air == air && time >= h.Start - 0.2 && time <= h.End + 0.2)) continue;
            // Non-forced release checks the live input and changes just this
            // lane. The forced variant overwrites both lanes' pressing flags.
            enemy.SetLongPressEffect(false, air, false);
        }
    }

    private static readonly bool[] BothLanes = { false, true };

    internal static bool[] SkippedNotes { get; private set; } = Array.Empty<bool>();
    private static void ExcludeEarlierNotes(StageBattleComponent stage, double start)
    {
        var notes = stage.GetMusicData();
        var skipped = new bool[notes.Count];
        var lastWindow = start;
        for (int i = 1; i < notes.Count; i++)
        {
            var note = notes[i];
            if (Number(note.tick) + 0.0005 >= start) continue;
            skipped[i] = true;
            lastWindow = Math.Max(lastWindow, Number(note.missTick));
        }
        // Native lookup buckets are milliseconds. Keep adjacent notes on the
        // other lane and remove only the old note's remaining judgement slots.
        var orders = stage.m_TimeNodeOrders;
        for (int ms = Math.Max(0, (int)Math.Floor(start * 1000) - 10);
             ms <= (int)Math.Ceiling(lastWindow * 1000) + 10; ms++)
        {
            if (!orders.TryGetValue(ms, out var bucket) || bucket == null) continue;
            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                int idx = bucket[i].idx;
                if ((uint)idx < (uint)skipped.Length && skipped[idx]) bucket.RemoveAt(i);
            }
        }
        SkippedNotes = skipped;
    }

    private static void ReleaseLongPressState()
    {
        // These tweeners belong to the preloaded stars for the whole scene.
        var tweens = Il2Cpp.LongActionController.s_StarTweeners;
        if (tweens != null)
            for (int i = 0; i < tweens.Count; i++)
                if (tweens[i] != null) Il2CppDG.Tweening.TweenExtensions.Rewind(tweens[i], true);
        var input = GameGlobal.gGameTouchPlay;
        input.isPunchBegan = input.isJumpBegan = false;
        input.isPunchStay = input.isJumpStay = false;
        input.isPunchEnded = input.isJumpEnded = input.isPunch = false;
        input.m_PressHardTime = Il2CppSystem.Decimal.Zero;
        input.m_CurFingerIds?.Clear();
        var girl = GlobalManagers.girlManager;
        girl.UnLockActionProtect();
        // Use the full native release path, including role animation, ghost,
        // sound and character-specific effects, rather than only particles.
        BattleEnemyManager.instance.SetLongPressEffect(false, false, true);
        BattleEnemyManager.instance.SetLongPressEffect(false, true, true);
        girl.PlayLongEffectSound(false);
        girl.m_DownHitTime?.Clear();
        girl.m_MulHitTime = girl.m_MulHitHardTime = Il2CppSystem.Decimal.Zero;
    }

    internal static SeekResult Apply(StageBattleComponent stage, AudioSource bgm, SeekPlan plan, bool? resumeAfterSeek = null)
    {
        var music = GameGlobal.gGameMusic ?? throw new InvalidOperationException("谱面尚未加载");
        var scene = GameGlobal.gGameMusicScene ?? throw new InvalidOperationException("场景尚未加载");
        if (music.objTimer?.events == null || scene.stepTimer?.events == null)
            throw new InvalidOperationException("谱面事件尚未就绪");
        var keepPaused = !(resumeAfterSeek ?? !stage.isPause);
        var clock = GameGlobal.stopwatch;
        var step = "暂停当前播放";
        try
        {
            if (!stage.isPause) stage.Pause(true);
            stage.StopResumeCoroutine();
            step = "复位判定与谱面终点";
            // GameMusic.Reset -> GameTouchPlay.Init replaces trigger 2, but
            // UnRegEvent only drops the registry entry. TouchScript retains the
            // old handler object and would call it again on every later input.
            var touch = GameGlobal.gTouch;
            var registry = GTrigger.m_EventTriggers;
            if (registry != null && registry.Length > 2)
            {
                var oldInput = registry[2]?.TryCast<GEventHandler<uint>>();
                if (oldInput != null)
                {
                    touch?.RemoveCustomEvent(oldInput);
                    oldInput.ClearEvent();
                }
            }
            Il2Cpp.LongActionController.StopStars();
            Il2Cpp.LongActionController.PlayLongPressEffect(false, false);
            Il2Cpp.LongActionController.PlayLongPressEffect(false, true);
            music.Reset();
            // Reset() leaves these input and judgement caches on GameMusic.
            music.catchHeadNotes?.Clear();
            music.catchNotes?.Clear();
            music.fingers?.Clear();
            music.m_IsTriggerHurt = false;
            music.m_MulHitTime = music.m_MulHitHardTime = 0;
            touch?.Reset();
            stage.ResetAll();
            stage.Pause(true);
            stage.InitTimeNodeOrder();
            if (stage.lastTnoIndex <= 0 || Number(stage.lastTnoTime) <= 0)
                throw new InvalidOperationException("复位后谱面终点无效，已暂停");
            ExcludeEarlierNotes(stage, plan.GameSeconds);
            BattleEnemyManager.instance.Init();
            BattleEnemyManager.instance.PreloadCreateBattleEnemy();
            var boss = Il2Cpp.Boss.Instance;
            if (boss?.spineActionController != null)
            {
                bool entered = false, anyEntry = false;
                double lastTransition = double.NegativeInfinity;
                var chart = stage.GetMusicData();
                for (int i = 0; i < chart.Count; i++)
                {
                    var note = chart[i];
                    string action = note.noteData.boss_action;
                    if (action != "in" && action != "out") continue;
                    double shown = Number(note.showTick);
                    if (shown > plan.GameSeconds) continue;
                    if (action == "in") anyEntry = true;
                    if (shown < lastTransition) continue;
                    lastTransition = shown;
                    entered = action == "in";
                }
                if (entered != boss.curBossIsIn) boss.Play(entered ? "in" : "out", true);
                boss._BossHasEntered_k__BackingField = anyEntry;
            }
            step = "退出旧长条与角色动作";
            ReleaseLongPressState();

            // Notes are pooled for the lifetime of GameMain. Retain the pool and
            // reset its controllers instead of unloading/recreating the scene.
            var seen = new HashSet<IntPtr>();
            var poolObjects = new List<(GameObject Object, int Index, int SceneIndex)>();
            void Collect(GameObject? obj, int index, int sceneIndex)
            {
                if (obj == null || !seen.Add(obj.Pointer)) return;
                poolObjects.Add((obj, index, sceneIndex));
                // Each child Init appends itself to a parent that may occupy
                // a later pool slot. Clear every parent before any child Init.
                var hold = obj.GetComponent<Il2Cpp.LongPressController>();
                hold?.m_LongChild?.Clear();
            }
            if (scene.preloads != null)
                for (var i = 0; i < scene.preloads.Length; i++) Collect(scene.preloads[i], i, 0);
            if (scene.preloads1 != null)
                for (var s = 0; s < scene.preloads1.Length; s++)
                {
                    var pool = scene.preloads1[s];
                    if (pool == null) continue;
                    for (var i = 0; i < pool.Count; i++) Collect(pool[i], i, s);
                }
            void ResetObject(GameObject obj, int index, int sceneIndex)
            {
                obj.SetActive(false);
                var controller = obj.GetComponent<Il2Cpp.BaseSpineObjectController>();
                var spine = obj.GetComponent<Il2Cpp.SpineActionController>();
                var enemy = controller?.TryCast<Il2Cpp.BaseEnemyObjectController>();
                if (enemy != null)
                {
                    enemy.ReleaseEvent();
                    enemy.m_HasMiss = enemy.m_IsBeAttacked = enemy.m_HasNoteResult = false;
                    enemy.m_IsBoom = enemy.m_ReleaseFlag = false;
                    enemy.nextNoteResult = 0;
                    if (enemy.TryCast<Il2Cpp.LongPressController>() is { } hold)
                    {
                        // Native .ctor sets Active = true, even for an unplayed
                        // sustain. It means eligible for judgement, not held.
                        hold.m_IsActive = true;
                        hold.m_IsHurt = false;
                        hold.m_FingerId = 0;
                    }
                    if (enemy.TryCast<Il2Cpp.MultHitEnemyController>() is { } multi)
                    {
                        multi.m_IsFlyAway = multi.m_IsPlayBossHitAnimatorState = false;
                        multi.m_HitCount = 0;
                        multi.m_AtkTime = multi.m_HitTime = 0;
                    }
                }
                // Pool variants may be arranged by note or by scene. Preserve
                // the object's own identity instead of inferring it from a slot.
                if (controller != null && controller.idx >= 0)
                {
                    index = controller.idx;
                    sceneIndex = controller.m_SceneIdx;
                }
                else if (spine != null && spine.m_Idx >= 0)
                {
                    index = spine.m_Idx;
                    sceneIndex = spine.m_SceneIdx;
                }
                // Re-register each note controller exactly once.
                // Remove its old pause registration before initializing it once.
                var pause = controller?.TryCast<IPause>();
                if (pause != null) GlobalDataBase.dbScene.RemovePause(pause);
                var update = controller?.TryCast<IUpdate>();
                if (update != null) GlobalDataBase.dbScene.RemoveUpdate(update);
                if (spine != null)
                {
                    spine.ClearTracks();
                    // Init is for newly loaded objects: it does not reset the
                    // action cache. PlayByData rejects a repeated action or a
                    // lower-priority action even after ClearTracks removed it.
                    // Reused notes must forget the previous hit/disappear state.
                    spine.m_ProtectLevel = 0;
                    spine.m_CurrentActionName = "";
                    spine.m_CurrentSpineActionName = "";
                    spine._curActionKey_k__BackingField = "";
                    spine.m_HasDestroy = false;

                    spine.skeletonAnimation?.Skeleton?.SetToSetupPose();
                    spine.m_IsPause = false;
                    if (enemy?.MusicData.isLongPressStart == true)
                        spine.SetAlpha(1f);
                    // SetAlpha marks a slider as faded, even at alpha 1. Native
                    // input skips its head until this judgement guard is cleared.
                    spine.m_HasAlpha = false;
                }
                // Spine.Init creates the slider mesh and its two stars. Reuse
                // those preloaded objects and only re-register the controller.
                if (controller != null)
                {
                    controller.Init(sceneIndex);
                    if (enemy != null)
                    {
                        // SetVisible skips all renderers when its cached bit
                        // already matches. A previous miss disabled them directly.
                        // Sustain controllers have no visual child of their own.
                        // Their head owns the shared slider renderer.
                        if (enemy.TryCast<Il2Cpp.LongPressController>() == null ||
                            (enemy.MusicData.isLongPressStart && obj.transform.childCount > 0))
                        {
                            controller.m_IsVisible = false;
                            controller.SetVisible(true);
                        }
                    }
                }
            }
            step = "复位音符对象";
            foreach (var entry in poolObjects) ResetObject(entry.Object, entry.Index, entry.SceneIndex);

            step = "清理本轮输入与计数";
            var notes = stage.GetMusicData();
            // MusicData.isLongPressing identifies sustain notes. Clearing it
            // changes the chart and makes their ticks produce EARLY/LATE again.
            // The live held-key lists were already reset by GameTouchPlay.Init.
            foreach (var counter in Counters) counter.SetValue(TaskStageTarget.instance, 0);
            stage.SetCombo(0, false);
            var role = BattleRoleAttributeComponent.instance;
            role.m_JudgeState = 0;
            role.early = 0;
            role.late = 0;

            step = "对齐音乐与谱面时间";
            var timers = new[] { music.objTimer, music.stepTimer, music.sceneObjTimer, scene.stepTimer };
            seen.Clear();
            foreach (var timer in timers)
            {
                if (timer == null || timer.totalTick <= 0 || !seen.Add(timer.Pointer)) continue;
                timer.Run();
                timer.SetPassTick(plan.TimerTick);
                timer.prePassedTick = plan.TimerTick;
                timer.m_curPassedTick = plan.TimerTick;
            }
            clock.Stop();
            clock.elapsed = plan.StopwatchTicks;
            music.m_LastMusicTick = plan.LastMusicMilliseconds;
            bgm.time = (float)plan.AudioSeconds;
            if (touch != null) touch.tickTime = (float)plan.GameSeconds;

            // Restore notes whose appearance precedes the destination but whose
            // judgement is still ahead. The native spawn path aligns animations.
            var visibleCount = 0;
            step = "恢复目标位置的音符";
            if (notes != null)
                for (var i = 1; i < notes.Count; i++)
                {
                    var note = notes[i];
                    if (SkippedNotes[i] || Number(note.showTick) > plan.GameSeconds || Number(note.missTick) <= plan.GameSeconds) continue;
                    BattleEnemyManager.instance.CreateBattleEnemy(i);
                    // CreateBattleEnemy starts at the appearance animation's
                    // beginning. Sample the destination before pausing, too;
                    // otherwise T can leave an in-flight note off screen.
                    var obj = scene.GetPreLoadGameObject(i);
                    var spine = obj?.GetComponent<Il2Cpp.SpineActionController>();
                    if (spine != null && obj!.activeInHierarchy)
                    {
                        spine.FixSpineAnim();
                        spine.ForceUpdateSkAnim(true);
                        if (keepPaused) spine.Pause();
                    }
                    visibleCount++;
                }
            step = "恢复播放状态";
            if (keepPaused)
            {
                FixUpdateTimer.PauseTimer();
                clock.Stop();
                bgm.Pause();
            }
            else
            {
                stage.Resume(false);
                DOTweenUtils.Resume();
                if (!bgm.isPlaying) bgm.Play();
                clock.Start();
            }
            return new(poolObjects.Count, visibleCount, keepPaused);
        }
        catch (Exception ex)
        {
            // Never fall back to GameRestart: an unsuccessful seek should leave
            // a paused, inspectable stage, not replay the loading/intro sequence.
            try { stage.Pause(true); } catch { }
            try { clock.Stop(); } catch { }
            try { bgm.Pause(); } catch { }
            throw new InvalidOperationException($"{step}失败：{ex.Message}", ex);
        }
    }

    private static double Number(Il2CppSystem.Decimal value) => double.Parse(value.ToString(), CultureInfo.InvariantCulture);
}

internal readonly record struct SeekResult(int ResetObjects, int VisibleNotes, bool Paused);


