using BetterSort.Data;
using BetterSort.UI;
using Il2Cpp;
using MuseDashMirror;

namespace BetterSort;

/// <summary>
/// BetterSort mod 入口。继承 <see cref="MuseDashMirror.Main"/>(MuseDashMirror 提供,
/// 自动管理字体加载等 Muse Dash 特定资源)。
/// </summary>
internal class Main : MuseDashMirror.Main
{
    private static bool _uiInitialized;

    // 把 lambda 存为静态字段,便于 OnDeinitializeMelon 精确 -= 卸载,
    // 避免 MelonLoader 重载 mod 时订阅翻倍(每个 F8 触发两次重排)。
    private static readonly Action<Sort.SortMode> _onSortModeChanged = mode =>
    {
        SortIndicator.Refresh();
        SortPopupMenu.OnSortModeChanged();
        // v0.3:选歌器窗口打开时,排序模式变更只重排窗口内显示,不触碰游戏本体列表。
        // 玩家点歌才走 Navigator.JumpTo 写入游戏本体。
        try { SelectorWindow.OnSortModeChanged(); }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] 窗口重排失败:{ex.Message}"); }

        // v0.6.2:对现有列表原地重排(不再 RefreshStageDisplayMusics(-1)——
        // 那会把玩家标签/等级筛选重置掉,列表 314→124 且混入低等级行)。
        // v0.6.10:侧边栏开着时**推迟**——点一次侧边栏排序会同时触发游戏 FSV 全量
        // 重画(轻微卡顿残留的根源);关侧边栏时一次性同步(见 SelectorWindow.Close)。
        if (!SelectorWindow.IsOpen)
        {
            ReapplyGameListSort("排序模式变更");
            SortListStart.Request();
        }
    };

    private static readonly Action<bool> _onAscendingChanged = _ =>
    {
        SortIndicator.Refresh();
        SortPopupMenu.OnSortModeChanged();
        try { SelectorWindow.OnSortModeChanged(); }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] 窗口重排失败:{ex.Message}"); }
        if (!SelectorWindow.IsOpen)
        {
            ReapplyGameListSort("升降序变更");
            SortListStart.Request();
        }
    };

    /// <summary>
    /// 对游戏当前列表原地重排(成员不变,只改顺序)。列表成员永远由游戏官方筛选管理。
    /// </summary>
    internal static void ReapplyGameListSort(string reason)
    {
        try
        {
            Patches.SortPatch.ReapplySortNow();
        }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] {reason}后重排失败:{ex.Message}"); }
    }

    /// <summary>
    /// 延迟同步状态机:侧边栏开着时改排序不即时重排游戏列表(卡顿),
    /// 关侧边栏后在下一帧应用——把"重排+FSV 重画"和"关窗"拆到两帧,单帧尖峰减半。
    /// <para>
    /// v0.6.27 扩展为"等列表就绪"状态机:之前只推迟一帧,但打完歌回选曲
    /// (<c>Loading → UISystem_PC</c>)时 <c>MusicTagManager</c> 初始化是异步的,
    /// 一帧后 <c>m_StageShowMusicUids</c> 可能仍为空——<c>ApplyStageOverlay</c>
    /// 在 <c>SortPatch.cs:258</c> 静默早退,然后游戏自己用官方顺序渲染,
    /// 体感就是"排序变回默认"。改成每帧检查列表 Count > 1 才执行,
    /// 超时 60 帧(约 1 秒)放弃并打诊断日志,避免无限等。
    /// </para>
    /// </summary>
    private static bool _pendingGameListSort;
    private static int _pendingGameListSortFrame;
    private const int MaxWaitFrames = 60;

    /// <summary>侧边栏关闭时登记,下一帧起每帧检查列表就绪后应用。SelectorWindow.Close / OnSceneWasLoaded 调用。</summary>
    internal static void RequestGameListSortOnNextFrame()
    {
        _pendingGameListSort = true;
        _pendingGameListSortFrame = 0;
    }

    /// <summary>
    /// 取消 <see cref="RequestGameListSortOnNextFrame"/> 登记的延迟重排。
    /// Navigator 点击跳转成功后调用:游戏列表已被写成窗口最终序,重排是纯冗余,
    /// 且它会按旧选中曲重定位 FSV 选中 + 触发重画,把跳转结果抢回旧歌。
    /// </summary>
    internal static void CancelPendingGameListSort()
    {
        _pendingGameListSort = false;
        _pendingGameListSortFrame = 0;
    }

    /// <summary>自上次进选曲后是否打过一场战斗(GameMain 场景)。视口重锚定的启用条件。</summary>
    private static bool _sawBattleSinceLastSelect;

    public override void OnInitializeMelon()
    {
        // 1. 注册 MelonPreferences 设置项。套 try/catch:注册失败(如 MelonLoader 偏好
        //    注册表状态异常)时只让设置相关功能降级(SortMode 等 getter 有 null 守卫,
        //    回退默认值),数据层加载/事件订阅/后台刷新照常执行,不再炸掉整个初始化。
        try
        {
            SettingManager.Register();
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[BetterSort] 设置注册失败(设置回退默认值):{ex.Message}\n{ex.StackTrace}");
        }

        // 2. 初始化数据层(注意顺序:notes 缓存要先于 ScoreRepository.Load 加载,
        //    ParseAll 的物量种子判定依赖"缓存是否为空")
        PackRepository.Load();
        DifficultyRepository.Load();
        ChartNotesRepository.LoadCache();
        ScoreRepository.Load();
        LeaderboardRepository.Load();
        MelonLogger.Msg("[BetterSort] 数据层初始化完成");

        // 3. 订阅排序模式变更事件,触发 UI 重排
        SettingManager.SortModeChanged += _onSortModeChanged;
        SettingManager.AscendingChanged += _onAscendingChanged;

        // 4. 后台拉取定数数据
        var refreshTask = DifficultyRepository.RefreshAsync(SettingManager.RefreshDifficultyData);
        refreshTask.ContinueWith(t =>
        {
            if (t.IsFaulted) MelonLogger.Error($"[BetterSort] DifficultyRepository.RefreshAsync 未捕获异常:{t.Exception}");
        }, TaskContinuationOptions.OnlyOnFaulted);

        // 在线曲包名(修复静态表过时:基础包/新曲包名不对);拿到后信息窗强制重读。
        // 注意:ContinueWith 续延跑在线程池线程,不能直接调 SongInfoPanel.Invalidate——
        // 它会无同步地清主线程 EnsureB50 正在分帧读写的 b50 状态(数据竞争)。
        // 用线程安全版请求,由主线程 Tick 消费。
        PackRepository.RefreshWebNamesAsync(SettingManager.RefreshDifficultyData)
            .ContinueWith(t =>
            {
                if (t.IsFaulted) MelonLogger.Warning($"[BetterSort] 曲包名任务异常:{t.Exception?.InnerException?.Message}");
                SongInfoPanel.InvalidateFromBackground();
            }, System.Threading.Tasks.TaskScheduler.Default);

        // moe 排名(玩家 ID=游戏账号 ID,从日志提取);先读缓存,账号 ID 已知时在线刷新
        MoeRankRepository.LoadCache();
        MoeRankRepository.RefreshAsync()
            .ContinueWith(t =>
            {
                if (t.IsFaulted) MelonLogger.Warning($"[BetterSort] moe 排名任务异常:{t.Exception?.InnerException?.Message}");
                SongInfoPanel.InvalidateFromBackground();
            }, System.Threading.Tasks.TaskScheduler.Default);

MelonLogger.Msg($"[BetterSort] v{MelonBuildInfo.ModVersion} 已初始化。排序模式:{SettingManager.SortMode}");
        MelonLogger.Msg($"[BetterSort] 循环={SettingManager.NextSortKeyName} 窗口={SettingManager.OpenWindowKeyName} 切档={SettingManager.CycleDifficultyKeyName}。等待场景就绪后建 UI...");
    }

    /// <summary>
    /// 每帧驱动所有 UI 组件的 Tick(各自内部有 initialized/isOpen 守卫,开销可忽略):
    /// 面板状态显隐 / 排序菜单外点关闭 / 侧边栏外点关闭 + hover 行计算 / 信息窗刷新。
    /// </summary>
    public override void OnUpdate()
    {
        // 延迟的列表同步(v0.6.27 "等列表就绪"状态机 / v0.6.33 修判定):每帧检查列表是否就绪。
        // 就绪判定 = count > 1,或列表 UI 已实际可见(此时列表内容必已是终态——
        // 旧版只认 count > 1,把"筛选后只剩/没有歌"的合法终态误判成未就绪,
        // 每次进选曲空转 60 帧 + 打一条误导性超时告警)。
        // ApplyStageOverlay 对 count<=1 本就 no-op,这里触发它无副作用。
        if (_pendingGameListSort)
        {
            _pendingGameListSortFrame++;
            bool listVisible = false;
            try { listVisible = UI.StageVisibility.IsSongListVisible; } catch { }
            if (TryGetShowUidCount(out var count) && (count > 1 || listVisible))
            {
                _pendingGameListSort = false;
                ReapplyGameListSort("列表就绪,同步排序");
            }
            else if (_pendingGameListSortFrame >= MaxWaitFrames)
            {
                // 超时:游戏长时间没填列表(对象不可读/列表 UI 也迟迟不可见),放弃并打诊断
                _pendingGameListSort = false;
                MelonLogger.Warning(
                    $"[BetterSort] 延迟排序超时 {_pendingGameListSortFrame} 帧," +
                    $"列表仍未就绪(count={count},visible={listVisible}),跳过本轮排序");
            }
        }
        StageVisibility.Tick();
        // v0.6.30 回选曲视口重锚定:跟在 StageVisibility.Tick 后,用的是本帧刷新过的可见性
        ViewportReanchor.Tick();
        SortPopupMenu.Tick();
        DifficultyBar.Tick();
        SelectorWindow.Tick();
        SelectorWindow.OpenBackgroundTick(); // v0.6.17 开窗分帧任务驱动
        SongInfoPanel.Tick();
        // v0.6.28 FSV 重画去重:帧末消费"排序列表已写回"的重画请求。
        // 游戏管线在请求之后已用当前版本重画过(进/出详情页的官方重建自带)就跳过,
        // 否则补一次——旧版在 Postfix 里同步强制重画,与游戏自带重画重复且
        // (v0.6.29 修正窗口后)不会再落到游戏选中/滚动定位之后打飞视口。
        Patches.SortPatch.TickFsvRefresh();
        SortListStart.Tick();
        Diagnostics.SortStateSnapshot.Tick();
    }

    /// <summary>读 m_StageShowMusicUids.Count,带 fake-null 守卫。</summary>
    private static bool TryGetShowUidCount(out int count)
    {
        count = 0;
        try
        {
            var mgr = Il2Cpp.MusicTagManager.instance;
            if (mgr == null) return false;
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) return false;
            var uids = dbm.m_StageShowMusicUids;
            if (uids == null) return false;
            count = uids.Count;
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 读 m_StageShowMusicUids 异常:{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// MuseDashMirror 的 SceneInfo.OnEnterGameScene 在 IL2CPP 版不可靠(根本不触发),
    /// 改用 MelonLoader 基类的 OnSceneWasLoaded 钩子。
    /// Scene 名是 <c>GameMain</c>(其它场景如 Tutorial/Login/SelectMusic 不需要排序 UI)。
    /// </summary>
    public override void OnSceneWasLoaded(int buildIndex, string sceneName)
    {
        MelonLogger.Msg($"[BetterSort] OnSceneWasLoaded: scene='{sceneName}' buildIndex={buildIndex}");
        // v0.6.30:标记"打过一场战斗"——回选曲时据此启用视口重锚定。
        // 战斗→Loading→UISystem_PC 中间隔着 Loading 场景,不能用"上一场景"判断,用粘性标记。
        if (sceneName == "GameMain") _sawBattleSinceLastSelect = true;
        // 面板可见性按场景重扫(PnlStage/PnlPreparation 实例随场景失效)
        StageVisibility.ResetScene();
        if (IsSongSelectScene(sceneName))
        {
            // 增量重扫游戏日志,把本次会话新打的成绩并入缓存(只 stat 文件 mtime,通常零 IO 成本)
            ScoreRepository.Refresh();
            SongInfoPanel.Invalidate(); // 成绩可能变化,信息窗强制重读
            // moe 排名:启动时账号 ID 未知(日志没扫到登录事件)会在每次进选曲重试
            if (MoeRankRepository.PlayerId == null)
                MoeRankRepository.RefreshAsync()
                    .ContinueWith(t =>
                    {
                        if (t.IsFaulted) MelonLogger.Warning($"[BetterSort] moe 排名任务异常:{t.Exception?.InnerException?.Message}");
                        SongInfoPanel.InvalidateFromBackground();
                    }, System.Threading.Tasks.TaskScheduler.Default);
            EnsureUiReady();
            SortIndicator.Refresh();
            // v0.6.17 修复"打完歌后排序变回默认":回到 UISystem_PC 时
            // m_StageShowMusicUids 可能还没被游戏填好(Loading→UISystem_PC 的
            // 一帧间隔),直接 ReapplyGameListSort 会基于空/旧列表排序。
            // v0.6.27 升级:用 RequestGameListSortOnNextFrame 内部的状态机,
            // 每帧检查列表 Count > 1 才执行,直到就绪或超时 60 帧(约 1 秒)。
            RequestGameListSortOnNextFrame();
            // v0.6.30:武装回选曲视口重锚定——仅"刚打完歌回来"启用(锚点=战斗选中曲)。
            // 排序改了列表顺序,游戏的恢复若按旧索引走,选中/视口会落在别的歌上;
            // settle 后按 dbBattleStage.selectedMusicInfo.uid 核对并回正(见 ViewportReanchor)。
            ViewportReanchor.Arm(_sawBattleSinceLastSelect);
            // A fresh accuracy sort should show its first result, rather than retain
            // a previously selected unplayed song near the end of the sorted list.
            if (!_sawBattleSinceLastSelect && SettingManager.SortMode == Sort.SortMode.Achievement)
                SortListStart.Request();
            _sawBattleSinceLastSelect = false;
        }
        else if (_uiInitialized)
        {
            // 离开选曲场景,清掉 fake-null Unity 引用
            // P0-3 防御:侧边栏开着时切走场景,SelectorWindow.Cleanup 会销毁 canvas;
            // 但 _pendingGameListSort 仍是 true,下一帧 OnUpdate 会跑 ReapplyGameListSort
            // 访问已失效的 MusicTagManager.instance fake-null 抛异常
            // v0.6.27:帧计数也要复位,免得下次进选曲时旧计数残留导致超时阈值被瞬间触发。
            _pendingGameListSort = false;
            _pendingGameListSortFrame = 0;
            // v0.6.30:离开选曲场景同步解除视口重锚定,避免在别的场景空转到超时告警
            ViewportReanchor.Disarm();
            SortListStart.Cancel();
            try
            {
                SortIndicator.Cleanup();
                HotkeyListener.Cleanup();
                SelectorWindow.Cleanup();
                Navigator.InvalidatePnlCache();
                SortPopupMenu.Cleanup();
                DifficultyBar.Cleanup();
                SongInfoPanel.Cleanup();
                StageVisibility.Cleanup();
                _uiInitialized = false;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[BetterSort] 退出选曲清理失败:{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 哪些场景名算"选曲界面"。从用户实际日志归纳:
    /// <list type="bullet">
    ///   <item><c>UISystem_PC</c> —— PC 平台选曲界面</item>
    ///   <item><c>UISystem_Mobile</c> —— 手机平台(占位,未实测)</item>
    /// </list>
    /// 注意:<c>Loading</c> 不算(还在加载资源),<c>GameMain</c>(战斗)不算,
    /// <c>PnlMenu</c>(主菜单)也不算。
    /// </summary>
    private static bool IsSongSelectScene(string sceneName) =>
        sceneName == "UISystem_PC" || sceneName == "UISystem_Mobile";

    public override void OnDeinitializeMelon()
    {
        SettingManager.SortModeChanged -= _onSortModeChanged;
        SettingManager.AscendingChanged -= _onAscendingChanged;
        // 审计 HIGH 修复:Dispose OnEntryValueChanged 订阅(F8 重载防翻倍)
        SettingManager.UnregisterSubscriptions();

        SettingManager.SaveIfDirty();

        if (_uiInitialized)
        {
            SortIndicator.Cleanup();
            HotkeyListener.Cleanup();
            SelectorWindow.Cleanup();
            Navigator.InvalidatePnlCache();
            SortPopupMenu.Cleanup();
            DifficultyBar.Cleanup();
            SongInfoPanel.Cleanup();
            StageVisibility.Cleanup();
            _uiInitialized = false;
        }
        MelonLogger.Msg("[BetterSort] 已卸载。");
    }

    /// <summary>
    /// 首次进入选曲场景时建 UI;之后场景切来切去不重建。
    /// </summary>
    private static void EnsureUiReady()
    {
        if (_uiInitialized) return;
        try
        {
            MelonLogger.Msg("[BetterSort] 首次进入选曲场景,开始建 UI");
            SortIndicator.Initialize();
            HotkeyListener.Initialize();
            SortPopupMenu.Initialize();
            DifficultyBar.Initialize();
            SongInfoPanel.Initialize();
            if (SettingManager.UseSelectorWindow)
            {
                SelectorWindow.Initialize();
            }
            _uiInitialized = true;
            MelonLogger.Msg($"[BetterSort] UI 建好(右下排序菜单 / 左下难度选项 / 左侧信息窗 / {SettingManager.OpenWindowKeyName} 开侧边栏 / {SettingManager.NextSortKeyName} 切模式 / {SettingManager.CycleDifficultyKeyName} 切档)");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] UI 初始化失败:{ex.Message}");
            // 兜底清理:Initialize 序列中途抛异常时,已建好的组件必须清掉,
            // 否则它们的 _initialized 仍是 true(早退)、canvas 又随场景销毁变 fake-null,
            // 该组件从此永久失效(不再重建、Tick 静默 return)。
            try
            {
                SortIndicator.Cleanup();
                HotkeyListener.Cleanup();
                SelectorWindow.Cleanup();
                SortPopupMenu.Cleanup();
                DifficultyBar.Cleanup();
                SongInfoPanel.Cleanup();
                StageVisibility.Cleanup();
            }
            catch { /* 清理失败也只影响本场景 */ }
            // L1 修复:_uiInitialized 必须在 catch 块尾部显式清 false,
            // 否则下次进选曲场景 EnsureUiReady 看到 _uiInitialized=true 早退,
            // 但组件的 _initialized 全被 Cleanup 置 false —— UI 永久失效。
            _uiInitialized = false;
        }
    }
}
