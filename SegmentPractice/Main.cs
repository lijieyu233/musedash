using System.Globalization;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Il2CppAssets.Scripts.Database;
using Il2CppAssets.Scripts.GameCore.Managers;
using Il2CppAssets.Scripts.GameCore.HostComponent;
using Il2CppAssets.Scripts.PeroTools.Commons;
using Il2CppAssets.Scripts.PeroTools.Managers;
using Il2CppDYUnityLib;
using Il2CppFormulaBase;
using Il2CppGameLogic;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;

namespace SegmentPractice;

public sealed class Main : MelonMod
{
    internal static Main? Current;
    internal static bool PracticeSession;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string DirectoryPath => Path.Combine(MelonEnvironment.UserDataDirectory, "SegmentPractice");
    private static string SettingsPath => Path.Combine(DirectoryPath, "settings.json");
    private PracticeSettings _settings = new();
    private SegmentRange _range = new();
    private PlaybackRequest? _request;
    private bool _battle, _panel, _active, _awaitingSeek, _restartRequested, _guardsReady;
    private bool _finishRequested;
    private int _sceneGeneration;
    private double _lastSeekMilliseconds;
    private int _round;
    private string _chart = "";
    private string _jumpText = "00:20.000";
    private string _status = "";
    private float _lastTelemetry, _seekAt, _nextProbe;
    private InPlaceSeek.HoldWindow[] _holds = Array.Empty<InPlaceSeek.HoldWindow>();
    private float _nextHoldCheck;
    private double _seekTarget;
    private double _clockOffset;
    private Font? _font;
    private int _judgementCount;
    private readonly List<double> _accuracyDeadlines = new();
    private int _expiredPoints;
    private double _accuracy = 100;
    private readonly List<object> _events = new();
    private readonly List<double> _recentSpawnTicks = new();
    private int _spawnEvents;

    public override void OnInitializeMelon()
    {
        Current = this;
        Directory.CreateDirectory(DirectoryPath);
        try { if (File.Exists(SettingsPath)) _settings = JsonSerializer.Deserialize<PracticeSettings>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception ex) { MelonLogger.Warning("读取片段设置失败： " + ex.Message); }
        _settings.Charts ??= new();
        try
        {
            // A practice run must never enter the game's normal result/save pipeline.
            Patch(typeof(StageBattleComponent), nameof(StageBattleComponent.End), nameof(BlockEnd));
            Patch(typeof(GameMusic), nameof(GameMusic.BattleEnd), nameof(BlockEnd));
            Patch(typeof(StageBattleComponent), nameof(StageBattleComponent.Dead), nameof(OnDeath));
            Patch(typeof(GameMissPlay), nameof(GameMissPlay.MissCube), nameof(AllowMiss));
            Patch(typeof(StatisticsManager), nameof(StatisticsManager.UploadScore), nameof(BlockResult));
            Patch(typeof(StatisticsManager), nameof(StatisticsManager.OnBattleEnd), nameof(BlockResult));
            Patch(typeof(MusicTagDifficultyAdditionalConditionsManager), nameof(MusicTagDifficultyAdditionalConditionsManager.UpdateSongSavedResult), nameof(BlockResult));
            _guardsReady = true;
            Patch(typeof(GameMusicScene), nameof(GameMusicScene.AddObjTrigger), nameof(ObserveSpawn));
        }
        catch (Exception ex) { _status = "练习功能未启用：结果隔离钩子不可用"; MelonLogger.Error(ex.ToString()); }
        MelonLogger.Msg("SegmentPractice 0.4.10 已加载。Q 面板 / T 跳转 / Ctrl+T 跳转继续 / S 暂停或继续 / R 重开");
    }

    private void Patch(Type type, string methodName, string prefix)
    {
        var method = AccessTools.Method(type, methodName) ?? throw new MissingMethodException(type.Name, methodName);
        HarmonyInstance.Patch(method, prefix: new HarmonyMethod(typeof(Main), prefix));
    }

    private static bool BlockResult() => !PracticeSession;
    private static bool AllowMiss(int __0, ref bool __result)
    {
        if (!PracticeSession || (uint)__0 >= (uint)InPlaceSeek.SkippedNotes.Length || !InPlaceSeek.SkippedNotes[__0]) return true;
        __result = false;
        return false;
    }
    private static void ObserveSpawn(Il2CppSystem.Decimal __0)
    {
        if (!PracticeSession || Current == null) return;
        Current._spawnEvents++;
        Current._recentSpawnTicks.Add(DecimalNumber(__0));
        if (Current._recentSpawnTicks.Count > 20) Current._recentSpawnTicks.RemoveAt(0);
    }
    private static bool BlockEnd()
    {
        if (!PracticeSession) return true;
        if (Current != null) Current._finishRequested = true;
        return false;
    }
    private static bool OnDeath()
    {
        if (!PracticeSession) return true;
        if (Current != null) Current._finishRequested = true;
        return false;
    }

    public override void OnSceneWasLoaded(int buildIndex, string sceneName)
    {
        _sceneGeneration++;

        AddEvent("scene-loaded", new { sceneName, generation = _sceneGeneration });
        _battle = sceneName == "GameMain";
        if (_battle)
        {
            var db = GlobalDataBase.dbBattleStage;
            var chart = $"{db.musicUid}:{db.selectedDifficulty}";
            _active = false; PracticeSession = false; _round = 0;
            _judgementCount = 0; _accuracy = 100;
            _request = null; _finishRequested = false;
            _chart = chart;
            _range = _settings.Charts.TryGetValue(chart, out var savedRange) && savedRange != null ? savedRange : new();
            _jumpText = SegmentRange.Format(_range.StartSeconds);
            _status = "";
            _panel = false;
            _awaitingSeek = false; _restartRequested = false;
            _nextProbe = Time.unscaledTime + 2;
        }
        else if (sceneName != "Loading")
        {
            _active = false; PracticeSession = false; _awaitingSeek = false;
            _panel = false; _restartRequested = false;
        }
    }

    public override void OnUpdate()
    {
        if (!_battle) return;
        try
        {
            var stage = StageBattleComponent.instance;
            var bgm = AudioManager.instance.bgm;
            if (Input.GetKeyDown(KeyCode.Q)) _panel = !_panel;
            if (Input.GetKeyDown(KeyCode.T)) JumpFromInput(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl));
            if (Input.GetKeyDown(KeyCode.F6) && bgm?.clip != null)
            {
                _jumpText = SegmentRange.Format(bgm.time);
                _status = "";
            }
            if (Input.GetKeyDown(KeyCode.R) && stage != null && (stage.isInGame || stage.isPause))
            {
                if (PracticeSession && _request != null) Retry();
                else { BattleHelper.GameRestart(); return; }
            }
            if (Input.GetKeyDown(KeyCode.S)) TogglePause();

            if (_finishRequested && stage != null)
            {
                _finishRequested = false;
                _active = false;
                _status = "本次播放结束。可跳转、按 R 重练或返回选曲";
                _panel = true;
                if (!stage.isPause) stage.Pause(true);
            }

            if (_restartRequested && stage != null && bgm?.clip != null && (stage.isInGame || stage.isPause))
            {
                _restartRequested = false;
                if (_active)
                {
                    _awaitingSeek = true;
                    SeekInCurrentScene(stage, bgm);
                    return;
                }
            }
            if (stage == null || bgm == null) return;
            if (stage.isInGame || stage.isPause) UpdateAccuracy(stage);
            if (_active && (stage.isPause || !stage.isInGame || !bgm.isPlaying) && Time.unscaledTime - _lastTelemetry > 1f)
            {
                _lastTelemetry = Time.unscaledTime;
                WriteTelemetry(stage, bgm, "waiting");
            }
            if (!stage.isInGame || stage.isPause || !bgm.isPlaying) return;

            if (_active && !_awaitingSeek && Time.unscaledTime >= _nextHoldCheck)
            {
                _nextHoldCheck = Time.unscaledTime + 0.15f;
                InPlaceSeek.ReleaseOrphanedEffects(_holds, stage.timeFromMusicStart);
            }
            if (_active && !_awaitingSeek && Time.unscaledTime - _lastTelemetry > 1f)
            {
                _lastTelemetry = Time.unscaledTime;
                var drift = Math.Abs(stage.timeFromMusicStart - bgm.time - _clockOffset);
                WriteTelemetry(stage, bgm, "running");
                if (Time.unscaledTime - _seekAt > 1f && drift > 0.5f)
                {
                    _active = false; _status = $"音乐与谱面相差 {drift:F2} 秒，已暂停";
                    stage.Pause(true);
                    _panel = true;
                    MelonLogger.Error(_status);
                }
            }
            if (!PracticeSession && Time.unscaledTime >= _nextProbe)
            {
                _nextProbe = Time.unscaledTime + 60;
                WriteTelemetry(stage, bgm, "baseline");
            }
        }
        catch (Exception ex)
        {
            _active = false; _awaitingSeek = false; _status = "练习异常：" + ex.Message;
            _restartRequested = false; _finishRequested = false; _panel = true;
            AddEvent("error", new { message = ex.Message });
            MelonLogger.Error(ex.ToString());
        }
    }

    private void SeekInCurrentScene(StageBattleComponent stage, AudioSource bgm)
    {
        if (_request == null) { _active = false; _awaitingSeek = false; return; }
        var generation = _sceneGeneration;
        var audit = System.Diagnostics.Stopwatch.StartNew();
        WriteTelemetry(stage, bgm, "before-seek");
        _clockOffset = stage.timeFromMusicStart - bgm.time;
        var requestedTarget = _request.PlaybackStart;
        _holds = InPlaceSeek.ReadHolds(stage);
        var target = InPlaceSeek.FindSafeStart(_holds, requestedTarget, _clockOffset);
        _seekTarget = target;
        var plan = SeekPlan.Create(target, _clockOffset, Il2CppSystem.Diagnostics.Stopwatch.Frequency, FixUpdateTimer.precision);
        var result = InPlaceSeek.Apply(stage, bgm, plan, _request.ResumeAfterSeek);
        _judgementCount = 0; _accuracy = 100;
        audit.Stop();
        _lastSeekMilliseconds = audit.Elapsed.TotalMilliseconds;
        _awaitingSeek = false;
        _seekAt = Time.unscaledTime;
        _round++;
        var resultText = $"已跳转至 {SegmentRange.Format(target)}，继续播放";
        if (result.Paused) resultText = $"已定位至 {SegmentRange.Format(target)}，按 S 继续";
        _status = target < requestedTarget - 0.01
            ? $"目标位于长条中，已前移至 {SegmentRange.Format(target)}，从长条起点练习"
            : resultText;
        if (target < requestedTarget - 0.01) _panel = true;
        AddEvent("seek", new { requestedTarget, target, round = _round, gameTime = stage.timeFromMusicStart, audioTime = bgm.time,
            inPlace = generation == _sceneGeneration, generation = _sceneGeneration, elapsedMs = _lastSeekMilliseconds, result });
        WriteTelemetry(stage, bgm, "after-seek");
        MelonLogger.Msg($"{resultText}；跳转 {_lastSeekMilliseconds:F1} ms，重置 {result.ResetObjects} 个对象，恢复 {result.VisibleNotes} 个音符，场景代数 {_sceneGeneration}");
    }

    private static double DecimalNumber(Il2CppSystem.Decimal number) => double.Parse(number.ToString(), CultureInfo.InvariantCulture);

    private void WriteTelemetry(StageBattleComponent stage, AudioSource bgm, string phase)
    {
        object? Describe(FixUpdateTimer? timer) => timer == null ? null : new
        {
            FixUpdateTimer.precision, timer.passedTick, timer.prePassedTick, timer.passedCount, timer.m_curPassedTick,
            pass = DecimalNumber(timer.GetPassTick()), FixUpdateTimer.fInterval, timer.totalTick,
            eventSlots = timer.events?.Length, ticksLength = timer.m_Ticks?.Length
        };
        var music = GameGlobal.gGameMusic;
        if (music?.objTimer == null || bgm?.clip == null) return;
        var notes = stage.GetMusicData();
        var noteVisuals = new List<object>();
        if (PracticeSession && notes != null)
            for (int i = 1; i < notes.Count && noteVisuals.Count < 8; i++)
            {
                var note = notes[i];
                if (DecimalNumber(note.showTick) > stage.timeFromMusicStart ||
                    DecimalNumber(note.missTick) <= stage.timeFromMusicStart) continue;
                var obj = GameGlobal.gGameMusicScene.GetPreLoadGameObject(i);
                var spine = obj?.GetComponent<Il2Cpp.SpineActionController>();
                var renderer = obj?.GetComponent<Renderer>();
                noteVisuals.Add(new { index = i, active = obj?.activeInHierarchy,
                    rendererEnabled = renderer?.enabled, action = spine?.m_CurrentActionName,
                    protection = spine?.m_ProtectLevel, paused = spine?.m_IsPause,
                    note.isLongPressStart, note.isLongPressEnd, note.endIndex,
                    tick = DecimalNumber(note.tick), show = DecimalNumber(note.showTick) });
            }
        var data = new
        {
            utc = DateTime.UtcNow, phase, chart = _chart, enabled = _active, session = PracticeSession, round = _round,
            mode = _request?.Mode.ToString(), request = _request, sceneGeneration = _sceneGeneration, seekMilliseconds = _lastSeekMilliseconds,
            target = _seekTarget, clockOffset = _clockOffset, range = _range, gameTime = stage.timeFromMusicStart, audioTime = bgm.time,
            audioLength = bgm.clip?.length, stage.musicStartTime, stopwatchMs = GameGlobal.stopwatch?.ElapsedMilliseconds,
            stage.isInGame, stage.isPause, stage.lastTnoIndex, lastTnoTime = DecimalNumber(stage.lastTnoTime),
            bgm.isPlaying, timeScale = Time.timeScale, timersPaused = FixUpdateTimer.IsPausing(),
            pauseRegistrations = GlobalDataBase.dbScene.Pauses?.Count,
            inputHandlers = GameGlobal.gTouch?.m_CustomEvent?.Count,
            sustainNotes = notes == null ? 0 : Enumerable.Range(0, notes.Count).Count(i => notes[i].isLongPressing),
            music.m_CurTime, music.m_LastMusicTick, music.m_TnoIdx,
            objTimer = Describe(music.objTimer), stepTimer = Describe(music.stepTimer), sceneTimer = Describe(music.sceneObjTimer),
            noteCount = notes?.Count,
            noteVisuals,
            longPressState = new
            {
                air = GameGlobal.gGameTouchPlay.PressCount(true),
                ground = GameGlobal.gGameTouchPlay.PressCount(false),
                BattleEnemyManager.instance.isAirPressing,
                BattleEnemyManager.instance.isGroundPressing,
                girlAction = GlobalManagers.girlManager.m_Sac?.m_CurrentActionName,
                starTweens = Il2Cpp.LongActionController.s_StarTweeners?.Count
            },
            spawnEvents = _spawnEvents, recentSpawnTicks = _recentSpawnTicks,
            perfect = Il2CppAssets.Scripts.GameCore.HostComponent.TaskStageTarget.instance.m_PerfectResult,
            great = Il2CppAssets.Scripts.GameCore.HostComponent.TaskStageTarget.instance.m_GreatResult,
            misses = Il2CppAssets.Scripts.GameCore.HostComponent.TaskStageTarget.instance.m_MissResult,
            firstNotes = notes == null ? null : Enumerable.Range(0, Math.Min(5, notes.Count)).Select(i => new
            { index = i, tick = DecimalNumber(notes[i].tick), show = DecimalNumber(notes[i].showTick), miss = DecimalNumber(notes[i].missTick) }).ToArray(),
            _events
        };
        var json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(Path.Combine(DirectoryPath, "runtime-state.json"), json);
        if (phase != "running") File.WriteAllText(Path.Combine(DirectoryPath, phase + ".json"), json);
        MelonLogger.Msg($"练习状态 {phase}: game={stage.timeFromMusicStart:F3} audio={bgm.time:F3} obj={DecimalNumber(music.objTimer.GetPassTick()):F3} round={_round}");
    }

    private void AddEvent(string name, object data)
    {
        _events.Add(new { utc = DateTime.UtcNow, name, data });
        if (_events.Count > 50) _events.RemoveAt(0);
    }

    private void RequestRestart(string reason)
    {
        if (!_active || _restartRequested || _awaitingSeek) return;
        _restartRequested = true; _status = "";
        AddEvent("restart", new { reason, round = _round });
    }

    private void JumpFromInput(bool resumeAfterSeek = false)
    {
        if (!SegmentRange.TryParseTime(_jumpText, out var target)) { _status = "请输入秒数或分:秒"; _panel = true; return; }
        JumpTo(target, resumeAfterSeek);
    }

    private void JumpTo(double target, bool resumeAfterSeek = false)
    {
        if (!_guardsReady) { _status = "结果隔离不可用，不能跳转"; _panel = true; return; }
        var clip = AudioManager.instance.bgm?.clip;
        if (clip == null) { _status = "请等歌曲加载后再跳转"; _panel = true; return; }
        try { _request = PlaybackRequest.ForJump(target, clip.length, resumeAfterSeek); }
        catch (ArgumentException ex) { _status = ex.Message; _panel = true; return; }
        _jumpText = SegmentRange.Format(target);
        PracticeSession = true; _active = true; _awaitingSeek = false; _finishRequested = false; _round = 0;
        RequestRestart("准备跳转至 " + _jumpText);
    }

    private void Retry()
    {
        if (!PracticeSession || _request == null) return;
        _active = true; _awaitingSeek = false; _finishRequested = false;
        RequestRestart("手动重练");
    }

    private void TogglePause()
    {
        var stage = StageBattleComponent.instance;
        if (stage == null || AudioManager.instance.bgm?.clip == null || (!stage.isInGame && !stage.isPause) || _awaitingSeek || _restartRequested) { _status = "请等待歌曲开始后再暂停"; return; }
        if (stage.isPause) { stage.Resume(false); DOTweenUtils.Resume(); _status = "已继续"; AddEvent("resume", new { audioTime = AudioManager.instance.bgm.time }); }
        else { stage.Pause(true); _status = "已暂停 · S 继续"; AddEvent("pause", new { audioTime = AudioManager.instance.bgm.time }); }
        WriteTelemetry(stage, AudioManager.instance.bgm, stage.isPause ? "paused" : "resumed");
    }

    // Project the remaining attainable accuracy over this run. A later
    // perfect cannot erase a deduction already made in this run.
    private void UpdateAccuracy(StageBattleComponent stage)
    {
        if (_judgementCount == 0)
        {
            var notes = stage.GetMusicData();
            if (notes == null || notes.Count < 2) return;
            _accuracyDeadlines.Clear();
            _expiredPoints = 0;
            double start = PracticeSession ? _seekTarget + _clockOffset : 0;
            for (int i = 1; i < notes.Count; i++)
            {
                var note = notes[i];
                if (Il2CppSystem.Decimal.ToDouble(note.tick) + 0.0005 < start) continue;
                double deadline = Il2CppSystem.Decimal.ToDouble(note.missTick);
                if (!note.isLongPressing && note.noteData.addCombo) _accuracyDeadlines.Add(deadline);
                // GetTrueAccuracyNew also gives a full point for each block,
                // heart and music pickup, independently of combo judgements.
                if (note.noteData.type is 2 or 6 or 7)
                    _accuracyDeadlines.Add(deadline);
            }
            _accuracyDeadlines.Sort();
            _judgementCount = _accuracyDeadlines.Count;
            if (_judgementCount == 0) { _judgementCount = -1; return; }
        }
        if (_judgementCount < 0) return;
        var tally = TaskStageTarget.instance;
        while (_expiredPoints < _judgementCount &&
               _accuracyDeadlines[_expiredPoints] < stage.timeFromMusicStart - 0.05)
            _expiredPoints++;
        double earned = tally.m_PerfectResult + tally.m_GreatResult * 0.5 + tally.m_Block +
            tally.m_EnergyCount + tally.m_MusicCount + tally.m_RedPoint;
        double possible = earned + _judgementCount - _expiredPoints;
        _accuracy = Math.Clamp(100 * possible / _judgementCount, 0, _accuracy);
    }

    private static string ClockText(float seconds)
    {
        int whole = (int)Math.Max(0, seconds);
        return $"{whole / 60:00}:{whole % 60:00}";
    }

    private static void DrawBar(Rect rect, float progress)
    {
        var oldColor = GUI.color;
        try
        {
            GUI.color = new Color(0.25f, 0.21f, 0.30f, 1);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            rect.width *= Math.Clamp(progress, 0, 1);
            GUI.color = new Color(1, 0.48f, 0.80f, 1);
            if (rect.width > 0) GUI.DrawTexture(rect, Texture2D.whiteTexture);
        }
        finally { GUI.color = oldColor; }
    }

    private void EnsureFont()
    {
        if (_font != null) return;
        var fonts = typeof(MuseDashMirror.UI.Fonts);
        fonts.GetMethod("LoadFonts", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
        _font = fonts.GetProperty("SourceHanSansCnHeavyFont", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as Font;
        _font ??= Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 18);
    }

    public override void OnGUI()
    {
        if (!_battle) return;
        try
        {
            EnsureFont();
            var bgm = AudioManager.instance.bgm;
            float duration = bgm?.clip?.length ?? 0;
            if (duration <= 0) return;
            float current = Math.Clamp(bgm!.time, 0, duration);
            float scale = Math.Min(Screen.width / 1920f, Screen.height / 1080f);
            if (scale <= 0) return;
            const float width = 352;
            var oldFont = GUI.skin.font;
            var oldMatrix = GUI.matrix;
            try
            {
                GUI.skin.font = _font;
                var hudScale = new Vector3(scale, scale, 1);
                GUI.matrix = oldMatrix * Matrix4x4.TRS(new Vector3((Screen.width - width * scale) / 2,
                    Screen.height - 139 * scale, 0), Quaternion.identity, hudScale);
                GUI.Box(new Rect(0, 0, width, 54), "");
                GUI.Label(new Rect(12, 5, 182, 28), $"准确率  {_accuracy:F2}%");
                GUI.Label(new Rect(193, 5, 147, 28), $"{ClockText(current)} / {ClockText(duration)}",
                    new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleRight });
                DrawBar(new Rect(12, 38, 328, 6), current / duration);
                if (!_panel) return;
                bool notice = !string.IsNullOrEmpty(_status);
                float height = 100 + (notice ? 50 : 0) + (PracticeSession ? 28 : 0);
                GUI.matrix = oldMatrix * Matrix4x4.TRS(new Vector3(Screen.width * 0.916f - width * scale,
                    Screen.height * 0.026f - 54 * scale, 0), Quaternion.identity, hudScale);
                GUI.Box(new Rect(0, 54, width, height), "");

                GUI.Label(new Rect(12, 58, 78, 25), "目标时间");
                var edited = GUI.TextField(new Rect(93, 56, 139, 27), _jumpText);
                // Letter shortcuts must not become part of a focused time field.
                if (edited != _jumpText && edited.All(c => char.IsDigit(c) || c == ':' || c == '.'))
                { _jumpText = edited; _status = ""; }
                if (GUI.Button(new Rect(244, 56, 96, 27), "收起 Q")) _panel = false;

                float max = Math.Max(0, duration - 0.5f);
                float selected = SegmentRange.TryParseTime(_jumpText, out var seconds) ? (float)Math.Clamp(seconds, 0d, max) : 0f;
                float next = GUI.HorizontalSlider(new Rect(12, 97, 328, 22), selected, 0, max);
                if (next != selected)
                {
                    _jumpText = SegmentRange.Format(Math.Floor(next * 1000d) / 1000d);
                    _status = "";
                }
                GUI.Label(new Rect(12, 121, 330, 26), "T 跳转   Ctrl+T 跳播   S 暂停   R 重开");
                if (notice) GUI.Label(new Rect(12, 151, 328, 50), _status, new GUIStyle(GUI.skin.label) { wordWrap = true });
                if (PracticeSession && GUI.Button(new Rect(240, height + 54 - 29, 100, 24), "返回选曲"))
                {
                    _active = false; _restartRequested = false;
                    BattleHelper.GameFinish();
                }
            }
            finally { GUI.matrix = oldMatrix; GUI.skin.font = oldFont; }
        }
        catch (Exception ex) { MelonLogger.Warning("跳转面板：" + ex.Message); }
    }
}

