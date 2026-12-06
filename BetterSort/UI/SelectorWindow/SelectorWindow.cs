using System.Collections.Generic;
using BetterSort.Data;
using BetterSort.Patches;
using BetterSort.Sort;
using Il2Cpp;
using Il2CppAssets.Scripts.Database;
using MuseDashMirror.UI;
using UnityEngine;
using UnityEngine.UI;

namespace BetterSort.UI;

/// <summary>
/// BetterSort 选歌器面板(v0.3.1 重做版)。
/// <para>不是全屏 modal,而是**右侧侧边面板**:锚定在屏幕右侧、垂直居中,~520 px 宽、
/// 75% 屏高,半透明深底,游戏的选曲界面在左边依然可见。</para>
/// <para>顶部有一行 8 个排序模式按钮(替代旧版的 SortDropdown),点哪个就立刻重排面板内的歌曲列表。</para>
/// <para>数据源 = 开窗瞬间的 <c>m_StageShowMusicUids</c>(游戏当前可见集合)。
/// 切排序时只刷新面板,游戏本体不变;点歌时由 Navigator 写入 + 跳转到目标曲目。</para>
/// </summary>
internal static class SelectorWindow
{
    private static GameObject? _canvasGo;
    private static GameObject? _panelGo;
    private static RectTransform? _panelRt;  // 外点关闭的矩形判定用
    private static RectTransform? _viewportRt; // hover 行计算的矩形判定用
    private static GameObject? _headerGo;
    private static RectTransform? _contentRt;
    private static ScrollRect? _scrollRect;
    private static Text? _countLabel;
    private static GameObject? _sortBarGo;
    private static bool _initialized;
    private static bool _isOpen;

    // 鼠标 hover 到的行索引(-1 = 无 hover)。信息窗(SongInfoPanel)按它跟随显示。
    // 几何计算得出(鼠标位置 + 行高 + 滚动偏移),不给每行挂事件(IL2CPP 下
    // 自定义 MonoBehaviour/接口实现不可用)。
    private static int _hoverIndex = -1;

    // 同帧内合并重排:点排序按钮会先改 SortMode 再改 Ascending,
    // 两个事件各触发一次 OnSortModeChanged,不合并的话 ~600 行列表一帧内全量重建两次。
    private static int _lastRebuildFrame = -1;

    // 开窗那帧的鼠标按下不能当成"面板外点击"(会把刚打开的窗口立刻关掉)
    private static int _openedFrame = -1;

    // 排序按钮顺序(v0.6):md/moe 定数右边跟各自的分数列,列序对齐:
    // 曲名→首字母,md→mdb50,md分→MdScore,moe→moeb50,moe分→MoeScore,达成率,分数,BPM;
    // 默认固定第一,曲包时间没有对应列,放最后。
    private static readonly SortMode[] _modes =
    {
        SortMode.Default,
        SortMode.Achievement,
        SortMode.MdScore,
        SortMode.Mdb50,
        SortMode.MoeScore,
        SortMode.Moeb50,
        SortMode.Score,
        SortMode.FirstLetter,
        SortMode.PackDate,
        SortMode.Bpm,
    };

    // 侧边面板尺寸(13 列内容,总宽 ~968)
    private const float PanelWidth  = 990f;
    private const float PanelHeightRatio = 0.75f;
    private const float HeaderHeight = 90f;
    private const float SortBarHeight = 44f;
    private const float ColHeaderHeight = 30f;

    // 当前窗口里已排序的歌曲列表(也是点击时要写回游戏的内容)
    private static List<SongInfo> _sortedSongs = new();

    public static bool IsReady() => _initialized;
    public static bool IsOpen => _isOpen;

    /// <summary>鼠标当前 hover 到的行对应的歌;不 hover 任何行时为 null。</summary>
    public static SongInfo? HoveredSong =>
        _hoverIndex >= 0 && _hoverIndex < _sortedSongs.Count ? _sortedSongs[_hoverIndex] : null;

    public static void Initialize()
    {
        if (_initialized) return;
        try
        {
            // M14 修复:防御性清旧 canvas。极端时序下,_initialized=false 走到这里时
            // 上一次的 _canvasGo 可能还在(UnityEngine.Object.Destroy 延迟到帧末,
            // 中间帧上 _canvasGo != null 但已被标记 destroyed)。不显式销毁会导致
            // 同一个 panel 出现两份 canvas:玩家看到的内容由后创建的 canvas 决定,但
            // 前一份的事件订阅/CanvasGroup 仍占据 sortingOrder,带来奇怪的交互表现。
            if (_canvasGo != null)
            {
                try { UnityEngine.Object.DestroyImmediate(_canvasGo); } catch { }
                _canvasGo = null;
            }

            // 1. Canvas (overlay)
            _canvasGo = CanvasUtils.CreateOverlayCanvas("BetterSortSelectorCanvas");
            if (_canvasGo == null) { MelonLogger.Warning("[BetterSort] SelectorWindow: 创建 canvas 失败"); return; }
            var canvas = _canvasGo.GetComponent<Canvas>();
            if (canvas != null)
            {
                canvas.sortingOrder = 32000;
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            }
            var raycaster = _canvasGo.GetComponent<UnityEngine.UI.GraphicRaycaster>();
            if (raycaster != null) raycaster.enabled = true;

            // 2. 右侧侧边面板
            _panelGo = CreatePanel(_canvasGo.transform);
            _panelRt = _panelGo.GetComponent<RectTransform>();

            // 3. Header(标题 + 计数 + 关闭提示)
            _headerGo = CreateHeader(_panelGo.transform, out _countLabel);

            // 4. 排序模式按钮栏(替代旧版 SortDropdown,集成在面板内)
            _sortBarGo = CreateSortBar(_panelGo.transform);

            // 5. 列标题 + ScrollRect
            CreateColumnHeader(_panelGo.transform);
            CreateScrollArea(_panelGo.transform, out _scrollRect, out _contentRt);

            // 6. 默认关闭
            _canvasGo.SetActive(false);
            _initialized = true;
            MelonLogger.Msg("[BetterSort] SelectorWindow 面板初始化完成(右侧边面板,集成排序按钮)");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SelectorWindow 初始化失败:{ex.Message}\n{ex.StackTrace}");
            // 清掉半成品,否则 _initialized 仍是 false,下次点入口按钮会再建一整套 Canvas 泄漏
            try
            {
                if (_canvasGo != null) UnityEngine.Object.Destroy(_canvasGo);
            }
            catch { /* 已销毁则忽略 */ }
            _canvasGo = null;
            _panelGo = null;
            _panelRt = null;
            _headerGo = null;
            _sortBarGo = null;
            _contentRt = null;
            _scrollRect = null;
            _countLabel = null;
        }
    }

    public static void Toggle()
    {
        if (!_initialized || _canvasGo == null) return;
        if (_isOpen) Close();
        else Open();
    }

    public static void Open()
    {
        if (!_initialized || _canvasGo == null) return;
        try
        {
            // 优化(v0.6.17):先激活 canvas 让玩家看到"打开"的反馈,再分帧做数据刷新;
            // 旧代码在帧内先调 ScoreRepository.Refresh(同步 stat 文件 mtime)+ RebuildList
            // (重绑 314 行),单帧尖峰大,玩家感觉"卡一下才出窗口"
            _canvasGo.SetActive(true);
            _isOpen = true;
            _openedFrame = Time.frameCount;
            _bindCursor = 0; // 确保 RebuildList 的分帧从 0 开始
            _lastRebuildFrame = -1; // 允许同帧后续 OnSortModeChanged 立即生效
            _bgRefreshNextFrame = 0; // P2-3:重置,避免上一窗口残留帧数导致新窗口首帧不动
            // P0-2 防御:玩家快连点 Open→Close→Open,关窗可能没回到状态 0,
            // 显式重置避免 Open 后 tick 跳到无效中间态
            ResetOpenBackground();

            // 分帧后台任务:由 OpenBackgroundTick 驱动,每帧做一小步
            _bgRefreshState = 1; // 1=下一帧开始刷数据,2=排序+重建
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"[BetterSort] SelectorWindow.Open 失败:{ex.Message}\n{ex.StackTrace}");
        }
    }

    // 分帧状态机(v0.6.17 替代 coroutine,避免新增 MelonEvents/CoroutineService 依赖)
    private static int _bgRefreshState; // 0=空闲,1=等下一帧刷数据,2=排+建
    private static int _bgRefreshNextFrame;

    public static void OpenBackgroundTick()
    {
        if (_bgRefreshState == 0) return;
        // 第一帧只标"等下一帧",实际工作在下一帧做,这样 Open 本身 0 工作量
        if (_bgRefreshNextFrame > Time.frameCount) return;
        _bgRefreshNextFrame = Time.frameCount;
        try
        {
            if (_bgRefreshState == 1)
            {
                try
                {
                    ScoreRepository.Refresh();
                    SongInfoPanel.Invalidate();
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[BetterSort] 开窗数据刷新失败:{ex.Message}");
                }
                _bgRefreshState = 2;
                return;
            }
            if (_bgRefreshState == 2)
            {
                try
                {
                    CaptureAndSort();
                    RebuildList();
                    RefreshSortBar();
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[BetterSort] 开窗初始化失败:{ex.Message}");
                }
                _bgRefreshState = 0;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] OpenBackgroundTick 异常:{ex.Message}");
            _bgRefreshState = 0;
        }
        // (Open 在 v0.6.17 拆成"激活 canvas + 切到分帧状态机"两步,
        // 重活 CaptureAndSort/RebuildList 走 OpenBackgroundTick)
    }

    /// <summary>
    /// 每帧驱动(由 <see cref="Main.OnUpdate"/> 调用):面板外点击关闭 + hover 行计算。
    /// </summary>
    public static void Tick()
    {
        // P0-1 防御:cleanup 之后 _initialized=false,Tick 不该继续驱动分帧绑定/外点/hover
        if (!_initialized) return;
        TickOutsideClick();
        TickHover();
        // 分帧绑定:上一批没绑完时继续(开窗/切排序的单帧尖峰分摊)。
        // _contentRt 判空守卫(v0.6.28 审计修复):窗口开着且绑定未完成时切场景,
        // canvas 已销毁而 OnSceneWasLoaded 的 Cleanup 尚未执行,对已销毁行 Bind 会抛
        // MissingReferenceException 且游标不前进,每帧重试刷错误并跳过同帧后续 Tick
        if (_isOpen && _bindCursor < _sortedSongs.Count && _contentRt != null) BindNextChunk();
    }

    /// <summary>
    /// 每帧检查:面板打开时,点击面板外(游戏 UI 或空白处)即关闭面板。
    /// 不用全屏遮罩挡点击——面板外的游戏按钮照常收到这次点击,浮窗同时关闭。
    /// </summary>
    public static void TickOutsideClick()
    {
        if (!_isOpen || _panelRt == null) return;
        try
        {
            if (!Input.GetMouseButtonDown(0) && !Input.GetMouseButtonDown(1)) return;
            // 开窗那一帧的按下就是"点入口按钮"本身,不能算外点
            if (Time.frameCount <= _openedFrame + 1) return;

            var pos = Input.mousePosition;
            if (RectTransformUtility.RectangleContainsScreenPoint(_panelRt, pos, null)) return;

            MelonLogger.Msg("[BetterSort] 点击面板外,关闭浮窗");
            Close();
        }
        catch
        {
            // Input 不可用(极少数输入设置)时静默降级:仍可用 F9 / 关闭按钮关窗
        }
    }

    public static void Close()
    {
        if (!_initialized || _canvasGo == null) return;
        // 优化(v0.6.17):先关掉 canvas 让玩家立即看到"关"的反馈,
        // 同步操作(RequestGameListSortOnNextFrame 内部 ReapplyGameListSort 走
        // 完整的 m_StageShowMusicUids 重排 + RefreshMusicFSV)推迟到下一帧
        _canvasGo.SetActive(false);
        _isOpen = false;
        // 行池保留:行随 canvas 隐藏,下次 Open 直接复用
        SortIndicator.Show();
        // 同步推迟到下一帧(OnUpdate 里 _pendingGameListSort)
        Main.RequestGameListSortOnNextFrame();
    }

    /// <summary>开窗后台状态机(OpenBackgroundTick 驱动)重置。</summary>
    public static void ResetOpenBackground()
    {
        _bgRefreshState = 0;
        _bgRefreshNextFrame = 0;
    }

    public static void OnSortModeChanged()
    {
        if (!_isOpen) return;
        // 同帧去重:批量设置(SetSortModeAndAscending)仍会连发模式/升降序两个事件,
        // 只重建一次;事件链读到的已是落定后的最终状态(见 SettingManager 批量暂存)。
        if (Time.frameCount == _lastRebuildFrame) return;
        _lastRebuildFrame = Time.frameCount;
        try
        {
            CaptureAndSort();
            RebuildList();
            RefreshSortBar();
            MelonLogger.Msg($"[BetterSort] SelectorWindow 重排:{SettingManager.SortMode} ({_sortedSongs.Count})");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SelectorWindow.OnSortModeChanged 失败:{ex.Message}");
        }
    }

    public static void Cleanup()
    {
        ClearRowChildren();
        // 行回调字典必须无条件清:ClearRowChildren 在 _contentRt 已失效时会提前 return,
        // 回调残留到下个场景(下场景 RebuildList 前也会清一次,这里是不变量兜底)
        SongRowView.ClearAllHandlers();
        if (_canvasGo != null) UnityEngine.Object.Destroy(_canvasGo);
        _canvasGo = null;
        _panelGo = null;
        _panelRt = null;
        _headerGo = null;
        _sortBarGo = null;
        _contentRt = null;
        _scrollRect = null;
        _countLabel = null;
        _sortedSongs.Clear();
        _isOpen = false;
        _hoverIndex = -1;
        _initialized = false;
        _lastRebuildFrame = -1;
        _bindCursor = 0;
        // P0-2 防御:场景切走可能让 OpenBackgroundTick 残留状态机在中间,
        // 重置防止 Cleanup→Initialize 周期里背景任务跑空(参考 P0-1)
        ResetOpenBackground();
    }

    // ============================================================
    // 数据层
    // ============================================================

    private static void CaptureAndSort()
    {
        _sortedSongs.Clear();

        var mgr = MusicTagManager.instance;
        if (mgr == null) return;
        var dbm = mgr.m_DbMusicTag;
        if (dbm == null) return;
        var showUids = dbm.m_StageShowMusicUids;
        var allMusicInfo = dbm.m_AllMusicInfo;
        if (showUids == null || allMusicInfo == null) return;

        // m_StageShowMusicUids 每项 UID 格式 "{专辑序号}-{歌序号}"(e.g. "27-2"),
        // 一首歌一条记录(不是按难度展开——uid 后缀与难度无关)。
        // 行内难度 = 等级落在筛选范围内的难度里最佳成绩的一档(见 SortPatch.BuildSongInfo)。
        SortPatch.GetLevelRange(dbm, out var levelLo, out var levelHi);
        SortPatch.DumpFilterDiagnostics(dbm);
        for (var i = 0; i < showUids.Count; i++)
        {
            var uid = showUids[i];
            if (string.IsNullOrEmpty(uid)) continue;
            if (!allMusicInfo.TryGetValue(uid, out var info) || info == null) continue;
            if (SortPatch.IsRandomSongCached(info, uid)) continue;

            _sortedSongs.Add(SortPatch.BuildSongInfo(uid, info, levelLo, levelHi));
        }

        SortEngine.ApplySort(_sortedSongs, SettingManager.SortMode, SettingManager.SortAscending);
    }

    // 行对象池(v0.6.6 卡顿优化):重建列表时复用已创建的行,只重绑文本/颜色,
    // 不再每次销毁重建 ~314 行 × 13 个 Text(4000+ 个 UI 对象一帧内进出,明显卡顿的根源)。
    private static readonly List<GameObject> _rowPool = new();
    private static readonly List<Text[]> _rowCells = new();

    // 分帧绑定游标(v0.6.11 卡顿收尾):开窗/切排序时行数据按每帧 RowsPerFrame 行
    // 渐进绑定,替代一帧绑完 314 行(重绑 4000+ 格文本的单帧尖峰)。
    // 顶部行先绑好,底部行几帧内追上;期间旧数据短暂残留,视觉上几乎不可察。
    private static int _bindCursor;
    private const int RowsPerFrame = 60;

    /// <summary>重建列表:确保行池规模 + 从头开始分帧绑定。当帧立即绑第一批。</summary>
    private static void RebuildList()
    {
        if (_contentRt == null) return;

        UpdateHeaderLabels();

        float rowHeight = SongRowView.RowHeight + 4f;

        // 复用已有行;不够的补建(新建即带正确数据),多余的销毁
        while (_rowPool.Count < _sortedSongs.Count)
        {
            var rowGo = SongRowView.Create(_contentRt, _sortedSongs[_rowPool.Count], _rowPool.Count,
                odd: (_rowPool.Count % 2 == 0), onClick: HandleRowClick, out var cells);
            _rowPool.Add(rowGo);
            _rowCells.Add(cells);
        }
        while (_rowPool.Count > _sortedSongs.Count)
        {
            var last = _rowPool[^1];
            _rowPool.RemoveAt(_rowPool.Count - 1);
            _rowCells.RemoveAt(_rowCells.Count - 1);
            if (last != null) UnityEngine.Object.DestroyImmediate(last);
        }

        _bindCursor = 0;
        // 绑定期禁点(v0.6.28 审计修复):行回调按槽位路由,未重绑的行显示的还是
        // 旧排序数据,点击会跳到新排序同槽位的另一首歌。先全部关掉行背景的
        // raycast,BindNextChunk 绑到一行恢复一行(不用 Button.interactable,
        // 那会把整行染成 disabled 灰色)
        for (var i = 0; i < _rowPool.Count; i++)
        {
            var rowGo = _rowPool[i];
            if (rowGo != null) SongRowView.SetRowClickable(rowGo, false);
        }
        BindNextChunk();

        var contentRT = _contentRt;
        var size = contentRT.sizeDelta;
        contentRT.sizeDelta = new Vector2(size.x, (_sortedSongs.Count + 1) * rowHeight);

        if (_scrollRect != null) _scrollRect.verticalNormalizedPosition = 1f;
    }

    /// <summary>从 _bindCursor 起绑一批行(RowsPerFrame),并摆好位置。Tick 每帧调用直到绑完。</summary>
    private static void BindNextChunk()
    {
        float rowHeight = SongRowView.RowHeight + 4f;
        var end = System.Math.Min(_bindCursor + RowsPerFrame, _sortedSongs.Count);
        for (var i = _bindCursor; i < end; i++)
        {
            var rowGo = _rowPool[i];
            SongRowView.Bind(rowGo, _rowCells[i], _sortedSongs[i], i, odd: (i % 2 == 0), onClick: HandleRowClick);
            // 绑定完成后恢复点击(见 RebuildList 的绑定期禁点说明)
            SongRowView.SetRowClickable(rowGo, true);
            var rt = rowGo.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchoredPosition = new Vector2(0, -(i + 1) * rowHeight);
            }
        }
        _bindCursor = end;
        SongRowView.TrimHandlers(_sortedSongs.Count);
    }

    /// <summary>
    /// 清空行对象与行回调。
    /// <paramref name="immediate"/>=true 时用 DestroyImmediate(重建场景:避免旧行活到帧末
    /// 与新行同帧叠加);false 用延迟 Destroy(关窗场景:整个 canvas 同帧隐藏,无所谓)。
    /// </summary>
    private static void ClearRowChildren(bool immediate = false)
    {
        // 池清理必须无条件执行:_contentRt 失效时下面会提前 return,而场景切换正是
        // 那种情况——池里留的全是 fake-null 行,下个场景 RebuildList 直接 Bind 会炸
        _rowPool.Clear();
        _rowCells.Clear();
        if (_contentRt == null) return;
        var toDestroy = new List<GameObject>();
        for (var i = 0; i < _contentRt.childCount; i++)
        {
            var child = _contentRt.GetChild(i);
            var go = child.gameObject;
            if (go.name.StartsWith(SongRowView.RowNamePrefix)) toDestroy.Add(go);
        }
        foreach (var go in toDestroy)
        {
            if (immediate) UnityEngine.Object.DestroyImmediate(go);
            else UnityEngine.Object.Destroy(go);
        }
        // 清掉所有 row 的回调(否则下次 RebuildList 时旧 index 还在,可能误触)
        SongRowView.ClearAllHandlers();
    }

    private static void HandleRowClick(int index)
    {
        if (index < 0 || index >= _sortedSongs.Count) return;
        var target = _sortedSongs[index];
        // 防回车二次触发:行按钮被选中后,回车会重复跳同一首
        UiSelect.Deselect();
        MelonLogger.Msg($"[BetterSort] SelectorWindow 点击: {target.Name} (uid={target.Uid} bucket={target.Bucket})");
        Close(); // Close 已经 Show 右下入口按钮
        // 跳转成功则取消 Close 刚登记的下一帧重排:列表已被 Navigator 写成窗口最终序,
        // 重排是纯冗余,且它会按"旧选中曲"(m_CurSelectedMusicInfo,游戏侧还停在跳转前
        // 那首)重定位 FSV 选中并触发 RefreshMusicFSV 重画,把刚跳过去的选中/视口抢回
        // 旧歌——这是"窗口里点歌跳转失败"的根因之一。跳转失败则保留重排兜底
        // (至少把窗口排序同步进游戏列表)。
        if (Navigator.JumpTo(_sortedSongs, target))
        {
            Main.CancelPendingGameListSort();
        }
    }

    private static void UpdateHeaderLabels()
    {
        if (_countLabel != null)
        {
            _countLabel.text = $"{_sortedSongs.Count} 首  ·  排序: {SortEngine.DisplayName(SettingManager.SortMode)} {(SettingManager.SortMode == SortMode.Default ? "" : (SettingManager.SortAscending ? "↑" : "↓"))}";
        }
    }

    private static void RefreshSortBar()
    {
        if (_sortBarGo == null) return;
        var current = SettingManager.SortMode;
        var ascending = SettingManager.SortAscending;
        for (var i = 0; i < _sortBarGo.transform.childCount && i < _modes.Length; i++)
        {
            var mode = _modes[i]; // v0.4.7 修复:必须用 _modes[i] 反查,绝不能 (SortMode)i ——
            // 子节点顺序跟枚举值顺序不一致,强转会按枚举值重写每个按钮的文字标签,
            // 造成"标签错位"(点写着 mdb50 的按钮实际触发 moe 定数排序的根因)。
            var child = _sortBarGo.transform.GetChild(i);
            var btn = child.GetComponent<Button>();
            if (btn == null) continue;
            bool isSel = mode == current;
            var selected = isSel ? new Color(0.95f, 0.55f, 0.20f, 1f) : new Color(0.20f, 0.22f, 0.30f, 0.95f);
            var block = btn.colors;
            block.normalColor = selected;
            // selectedColor 跟随选中态,否则 EventSystem 残留选中会让旧按钮保持橙色
            block.selectedColor = selected;
            block.highlightedColor = isSel ? new Color(1.0f, 0.65f, 0.30f, 1f) : new Color(0.32f, 0.38f, 0.50f, 0.95f);
            btn.colors = block;
            // 选中按钮文字加箭头,提示当前升降序
            var labelGo = child.GetChild(0);
            var t = labelGo.GetComponent<Text>();
            if (t != null)
            {
                t.text = SortEngine.DisplayName(mode) + (isSel ? (ascending ? " ↑" : " ↓") : "");
            }
        }
    }

    // ============================================================
    // UI 构建
    // ============================================================

    /// <summary>
    /// 每帧计算鼠标 hover 到哪一行(几何法):鼠标在滚动视口内的局部坐标 + Content
    /// 当前滚动偏移 → 行索引。行 i 锚点在 content 本地 y = -(i+1)*rowH(pivot 顶部),
    /// 行高 28 + 4px 间距;content 的 anchoredPosition.y 是相对视口顶部的偏移。
    /// 结果写入 <see cref="HoveredSong"/>,供信息窗跟随显示。
    /// </summary>
    private static void TickHover()
    {
        _hoverIndex = -1;
        if (!_isOpen || _viewportRt == null || _contentRt == null || _sortedSongs.Count == 0) return;
        try
        {
            var pos = Input.mousePosition;
            // ScreenSpaceOverlay 画布:camera 传 null
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_viewportRt, pos, null, out var local)) return;
            var vr = _viewportRt.rect;
            if (local.x < vr.xMin || local.x > vr.xMax || local.y < vr.yMin || local.y > vr.yMax) return;
            // 行宽比面板窄,右侧留白不算 hover
            if (local.x > vr.xMin + SongRowView.TotalWidth()) return;

            // viewport pivot 默认 (0.5,0.5),local.y 相对视口中心;
            // content 锚在视口顶部(本地 y = vr.yMax),它的 anchoredPosition.y 是
            // "内容顶部超出视口顶部的偏移"(滚动越深越大)。先换算到视口顶部基准
            // 再减偏移,得到鼠标在 content 本地坐标系的 y(负值向下)。
            var contentTopY = _contentRt.anchoredPosition.y;
            var rowH = SongRowView.RowHeight + 4f;
            var contentY = local.y - vr.yMax - contentTopY;
            if (contentY > 0) return;             // 顶部留白行高区
            var idx = (int)(-contentY / rowH) - 1;
            // v0.6.33(审查 P2#13):分帧绑定期内只允许 hover 已绑定区间——未绑定行
            // 显示的还是旧排序数据,而几何算出的 idx 对应新列表;不挡的话信息窗会
            // "悬停 A 行显示 B 歌"数帧(与绑定期禁点的理由相同,只是针对 hover)。
            if (idx >= _bindCursor) return;
            if (idx >= 0 && idx < _sortedSongs.Count) _hoverIndex = idx;
        }
        catch
        {
            _hoverIndex = -1;
        }
    }

    private static GameObject CreatePanel(Transform parent)
    {
        var go = new GameObject("Panel");
        go.transform.SetParent(parent, worldPositionStays: false);

        var rt = go.AddComponent<RectTransform>();
        // 右侧锚定,垂直居中,宽 990(v0.6 13 列),高 75% 屏幕
        rt.anchorMin = new Vector2(1, 0.5f);
        rt.anchorMax = new Vector2(1, 0.5f);
        rt.pivot     = new Vector2(1, 0.5f);
        rt.sizeDelta = new Vector2(PanelWidth, PanelHeightRatio * Screen.height); // 随实际分辨率,75% 屏高
        // 用 anchoredPosition 距右边 16px,垂直居中(0)
        rt.anchoredPosition = new Vector2(-16f, 0f);

        var bg = go.AddComponent<Image>();
        bg.color = new Color(0.04f, 0.05f, 0.08f, 0.92f);
        bg.raycastTarget = true;

        // 描边(左侧一条橙色竖条 + 顶角圆弧效果用 Outline?)
        // 简单点:再叠一个稍大半透明的暗背景,营造层次
        return go;
    }

    private static GameObject CreateHeader(Transform parent, out Text countLabel)
    {
        var go = new GameObject("Header");
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1);
        rt.anchorMax = new Vector2(1, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(0, HeaderHeight);
        rt.anchoredPosition = Vector2.zero;

        var bg = go.AddComponent<Image>();
        bg.color = new Color(0.08f, 0.10f, 0.16f, 0.95f);
        bg.raycastTarget = false;

        var font = SortIndicator.GetCjkFontOrDefault();

        // 左:BetterSort 大标题(橙色,加粗)
        var titleGo = new GameObject("Title");
        titleGo.transform.SetParent(go.transform, worldPositionStays: false);
        var titleRT = titleGo.AddComponent<RectTransform>();
        titleRT.anchorMin = new Vector2(0, 0);
        titleRT.anchorMax = new Vector2(0.45f, 1);
        titleRT.offsetMin = new Vector2(16, 0);
        titleRT.offsetMax = Vector2.zero;
        var titleT = titleGo.AddComponent<Text>();
        titleT.font = font;
        titleT.fontSize = 28;
        titleT.color = new Color(1f, 0.62f, 0.25f, 1f);
        titleT.alignment = TextAnchor.MiddleLeft;
        titleT.fontStyle = FontStyle.Bold;
        titleT.text = "BetterSort";
        titleT.raycastTarget = false;

        // 版本号 + 作者署名(v0.6.11 按反馈挪位):紧贴标题右侧同一行两格——
        // 第一格版本号(较亮),第二格署名(更淡)。截图框选位置。
        var verGo = new GameObject("Version");
        verGo.transform.SetParent(go.transform, worldPositionStays: false);
        var verRt = verGo.AddComponent<RectTransform>();
        verRt.anchorMin = new Vector2(0, 0.5f);
        verRt.anchorMax = new Vector2(0, 0.5f);
        verRt.pivot = new Vector2(0, 0.5f);
        verRt.anchoredPosition = new Vector2(178, 0);
        verRt.sizeDelta = new Vector2(70, 24);
        var verT = verGo.AddComponent<Text>();
        verT.font = font;
        verT.fontSize = 16;
        verT.color = new Color(0.72f, 0.60f, 0.42f, 1f); // 暗橙:和标题同族但弱一档
        verT.alignment = TextAnchor.MiddleLeft;
        verT.fontStyle = FontStyle.Bold;
        verT.text = MelonBuildInfo.ModVersion;
        verT.raycastTarget = false;

        var authorGo = new GameObject("Author");
        authorGo.transform.SetParent(go.transform, worldPositionStays: false);
        var authorRt = authorGo.AddComponent<RectTransform>();
        authorRt.anchorMin = new Vector2(0, 0.5f);
        authorRt.anchorMax = new Vector2(0, 0.5f);
        authorRt.pivot = new Vector2(0, 0.5f);
        authorRt.anchoredPosition = new Vector2(252, 0);
        authorRt.sizeDelta = new Vector2(170, 24);
        var authorT = authorGo.AddComponent<Text>();
        authorT.font = font;
        authorT.fontSize = 13;
        authorT.color = new Color(0.46f, 0.49f, 0.56f, 0.75f); // 更不显眼的灰
        authorT.alignment = TextAnchor.MiddleLeft;
        authorT.text = "Made By Thedeergod";
        authorT.raycastTarget = false;

        // 右上角按钮区(v0.4.5):[数量/排序状态] [刷新] [关闭 ✕]
        // 关闭在最右,刷新在关闭左边,数量文本再往左。
        var btnH = 44f;
        var closeGo = CreateHeaderButton(go.transform, font, "CloseBtn", "×", 56f, btnH, -12f);
        System.Action closeAction = Close; // IL2CPP:方法组不能隐式转 UnityAction,先转 Action
        closeGo.GetComponent<Button>().onClick.AddListener(closeAction);
        var refreshGo = CreateHeaderButton(go.transform, font, "RefreshBtn", "刷新", 72f, btnH, -76f);
        // v0.6.33(审查 P2#12):刷新按钮也要清 EventSystem 选中态(与排序钮/行点击同款)——
        // 旧版漏掉,按钮保持选中后回车(本意进歌)被 UGUI Submit 路由给刷新,
        // 每次回车重跑一次全量刷新,可无限重复
        System.Action refreshAction = () => { UiSelect.Deselect(); RefreshList(); };
        refreshGo.GetComponent<Button>().onClick.AddListener(refreshAction);

        var rightGo = new GameObject("CountLabel");
        rightGo.transform.SetParent(go.transform, worldPositionStays: false);
        var rightRT = rightGo.AddComponent<RectTransform>();
        rightRT.anchorMin = new Vector2(0.45f, 0);
        rightRT.anchorMax = new Vector2(1, 1);
        rightRT.offsetMin = Vector2.zero;
        rightRT.offsetMax = new Vector2(-152, 0); // 给刷新/关闭两个按钮让位
        countLabel = rightGo.AddComponent<Text>();
        countLabel.font = font;
        countLabel.fontSize = 16;
        countLabel.color = new Color(0.85f, 0.85f, 0.85f, 1f);
        countLabel.alignment = TextAnchor.MiddleRight;
        countLabel.text = "0 首  ·  点击右下角按钮或按 F9 关闭";
        countLabel.raycastTarget = false;

        return go;
    }

    /// <summary>Header 右上角的小按钮(刷新/关闭)。</summary>
    private static GameObject CreateHeaderButton(
        Transform parent, Font font, string name, string label, float w, float h, float rightOffset)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(1, 0.5f);
        rt.anchorMax = new Vector2(1, 0.5f);
        rt.pivot = new Vector2(1, 0.5f);
        rt.sizeDelta = new Vector2(w, h);
        rt.anchoredPosition = new Vector2(rightOffset, 0f);

        var img = go.AddComponent<Image>();
        img.color = Color.white; // 由 ColorBlock 接管
        img.raycastTarget = true;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = img;
        btn.colors = new ColorBlock
        {
            normalColor = new Color(0.22f, 0.25f, 0.35f, 0.95f),
            highlightedColor = new Color(0.36f, 0.42f, 0.56f, 0.95f),
            pressedColor = new Color(0.12f, 0.16f, 0.26f, 1f),
            selectedColor = new Color(0.22f, 0.25f, 0.35f, 0.95f),
            disabledColor = new Color(0.4f, 0.4f, 0.4f, 0.5f),
            colorMultiplier = 1f,
            fadeDuration = 0.06f,
        };

        var textGo = new GameObject("Label");
        textGo.transform.SetParent(go.transform, worldPositionStays: false);
        var trt = textGo.AddComponent<RectTransform>();
        trt.anchorMin = Vector2.zero;
        trt.anchorMax = Vector2.one;
        trt.offsetMin = Vector2.zero;
        trt.offsetMax = Vector2.zero;
        var t = textGo.AddComponent<Text>();
        t.font = font;
        t.fontSize = label == "×" ? 26 : 17;
        t.color = new Color(0.9f, 0.9f, 0.9f, 1f);
        t.alignment = TextAnchor.MiddleCenter;
        t.text = label;
        t.raycastTarget = false;
        return go;
    }

    /// <summary>刷新按钮:重读筛选结果 + 成绩,重建列表。改了游戏的等级/难度筛选后点一下即可。</summary>
    private static void RefreshList()
    {
        if (!_isOpen) return;
        try
        {
            ScoreRepository.Refresh();
            CaptureAndSort();
            RebuildList();
            RefreshSortBar();
            MelonLogger.Msg($"[BetterSort] SelectorWindow 手动刷新:{_sortedSongs.Count} 首");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SelectorWindow.RefreshList 失败:{ex.Message}");
        }
    }

    private static GameObject CreateSortBar(Transform parent)
    {
        var go = new GameObject("SortBar");
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1);
        rt.anchorMax = new Vector2(1, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(0, SortBarHeight);
        // 紧贴 Header 下方
        rt.anchoredPosition = new Vector2(0, -HeaderHeight);

        var bg = go.AddComponent<Image>();
        bg.color = new Color(0.06f, 0.08f, 0.12f, 0.95f);
        bg.raycastTarget = false;

        var font = SortIndicator.GetCjkFontOrDefault();
        // 10 个按钮(v0.6):均分宽度;字号随按钮变窄调小,避免"moe定数"四字溢出
        float padding = 4f;
        float btnW = (PanelWidth - padding * (_modes.Length + 1)) / _modes.Length;
        for (var i = 0; i < _modes.Length; i++)
        {
            var mode = _modes[i];
            var btnGo = new GameObject($"SortBtn_{mode}");
            btnGo.transform.SetParent(go.transform, worldPositionStays: false);
            var brt = btnGo.AddComponent<RectTransform>();
            brt.anchorMin = new Vector2(0, 0);
            brt.anchorMax = new Vector2(0, 0);
            brt.pivot = new Vector2(0, 0);
            brt.anchoredPosition = new Vector2(padding + i * (btnW + padding), padding);
            brt.sizeDelta = new Vector2(btnW, SortBarHeight - padding * 2);

            var img = btnGo.AddComponent<Image>();
            img.color = Color.white; // 立刻被 ColorBlock 覆盖
            img.raycastTarget = true;

            var btn = btnGo.AddComponent<Button>();
            btn.targetGraphic = img;
            var modeCopy = mode;
            System.Action wrapper = () => OnSortButtonClicked(modeCopy);
            btn.onClick.AddListener(wrapper);

            var block = new ColorBlock
            {
                normalColor      = new Color(0.20f, 0.22f, 0.30f, 0.95f),
                highlightedColor = new Color(0.32f, 0.38f, 0.50f, 0.95f),
                pressedColor     = new Color(0.10f, 0.15f, 0.25f, 1f),
                // selectedColor 必须和 normalColor 一致:EventSystem 的选中态会长期
                // 残留在最后一次点过的按钮上,设成橙色会出现"两个按钮同时高亮"
                selectedColor    = new Color(0.20f, 0.22f, 0.30f, 0.95f),
                disabledColor    = new Color(0.4f, 0.4f, 0.4f, 0.5f),
                colorMultiplier  = 1f,
                fadeDuration     = 0.06f,
            };
            btn.colors = block;

            var textGo = new GameObject("Label");
            textGo.transform.SetParent(btnGo.transform, worldPositionStays: false);
            var trt = textGo.AddComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = Vector2.zero;
            trt.offsetMax = Vector2.zero;
            var t = textGo.AddComponent<Text>();
            t.font = font;
            t.fontSize = 12; // 10 个按钮变窄,4 字标签("moe定数")需要更小字号才放得下
            t.color = Color.white;
            t.alignment = TextAnchor.MiddleCenter;
            t.text = SortEngine.DisplayName(mode);
            t.raycastTarget = false;
        }
        return go;
    }

    private static void OnSortButtonClicked(SortMode mode)
    {
        // 防回车二次触发(见 UiSelect 注释):侧边栏排序钮被选中后,回车会翻转升降序
        UiSelect.Deselect();
        if (SettingManager.SortMode == mode)
        {
            // 再次点击同一个排序按钮 → 翻转升降序(单值变更,事件照常单发)
            SettingManager.SetAscending(!SettingManager.SortAscending);
            return;
        }
        // 新模式 + 默认方向(FirstLetter 升序,其余降序)一次性写入:批量 API 只按
        // 实际变更触发一轮事件,OnSortModeChanged 事件链读到的已是最终状态。
        // 替代旧版 _suppressEventRebuild + ForceRebuild 抑制机制(v0.6.28)。
        SettingManager.SetSortModeAndAscending(mode, ascending: mode == SortMode.FirstLetter);
    }

    private static GameObject CreateColumnHeader(Transform parent)
    {
        var go = new GameObject("ColumnHeader");
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1);
        rt.anchorMax = new Vector2(1, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(0, ColHeaderHeight);
        rt.anchoredPosition = new Vector2(0, -(HeaderHeight + SortBarHeight));

        var bg = go.AddComponent<Image>();
        bg.color = new Color(0.10f, 0.12f, 0.18f, 0.95f);
        bg.raycastTarget = false;

        var font = SortIndicator.GetCjkFontOrDefault();
        float x = 0f;
        // 列序:定数与对应分数相邻成对(md >> md分、moe >> moe分,呼应信息窗
        // "md定数 >> md分数" 的行格式;旧版 md/moe 连排、md分/moe分 连排,
        // 第一个 ">>" 视觉上落在 moe 与 md分 之间,读起来像 "moe>>md分" 串对,
        // v0.6.36 按反馈交错重排)。装饰宽度与字号比按钮条略小(列头高 30,
        // 11号粗体);不可点,raycastTarget=false。
        const float SepColWidth = 18f;
        x = AddHeaderCell(go.transform, font, "#", x, SongRowView.IndexWidth, TextAnchor.MiddleCenter);
        x = AddHeaderCell(go.transform, font, "曲名", x, SongRowView.NameWidth);
        x = AddHeaderCell(go.transform, font, "档位", x, SongRowView.BucketWidth, TextAnchor.MiddleCenter);
        x = AddHeaderCell(go.transform, font, "难度", x, SongRowView.LevelWidth, TextAnchor.MiddleCenter);
        x = AddHeaderCell(go.transform, font, "md", x, SongRowView.MdWidth, TextAnchor.MiddleRight);
        x = AddHeaderSepCell(go.transform, font, x, SepColWidth);
        x = AddHeaderCell(go.transform, font, "md分", x, SongRowView.MdScoreWidth, TextAnchor.MiddleRight);
        x = AddHeaderCell(go.transform, font, "moe", x, SongRowView.MoeWidth, TextAnchor.MiddleRight);
        x = AddHeaderSepCell(go.transform, font, x, SepColWidth);
        x = AddHeaderCell(go.transform, font, "moe分", x, SongRowView.MoeScoreWidth, TextAnchor.MiddleRight);
        x = AddHeaderCell(go.transform, font, "达成率", x, SongRowView.AchievementWidth, TextAnchor.MiddleRight);
        x = AddHeaderCell(go.transform, font, "分数", x, SongRowView.ScoreWidth, TextAnchor.MiddleRight);
        x = AddHeaderCell(go.transform, font, "排名", x, SongRowView.RankWidth, TextAnchor.MiddleRight);
        x = AddHeaderCell(go.transform, font, "FC/AP", x, SongRowView.ComboWidth, TextAnchor.MiddleCenter);
        AddHeaderCell(go.transform, font, "BPM", x, SongRowView.BpmWidth, TextAnchor.MiddleRight);
        return go;
    }

    /// <summary>
    /// 列头分隔符 "&gt;&gt;":窄、灰、不可点。**不推进 x**——行的单元格布局不含分隔宽度,
    /// 分隔符若推进 x 会让列头从"md分"列起比行数据右偏 18/36px(v0.6.28 审计修复)。
    /// 落点在下一列的 12px 左内边距里,与右对齐的数字列头不重叠。
    /// </summary>
    private static float AddHeaderSepCell(Transform parent, Font font, float x, float width)
    {
        var go = new GameObject("HdrSep");
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot = new Vector2(0, 0);
        rt.anchoredPosition = new Vector2(x, 0);
        rt.sizeDelta = new Vector2(width, ColHeaderHeight);
        var t = go.AddComponent<Text>();
        t.font = font;
        t.fontSize = 11;
        t.fontStyle = FontStyle.Bold;
        t.color = new Color(0.55f, 0.58f, 0.66f, 0.9f);
        t.alignment = TextAnchor.MiddleCenter;
        t.text = ">>";
        t.raycastTarget = false;
        return x; // 不推进 x:行布局不含分隔宽度,列头必须与行同布局
    }

    private static float AddHeaderCell(Transform parent, Font font, string text, float x, float width, TextAnchor align = TextAnchor.MiddleLeft)
    {
        var go = new GameObject("Hdr_" + text);
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot = new Vector2(0, 0);
        rt.anchoredPosition = new Vector2(x + 6f, 0);
        rt.sizeDelta = new Vector2(width - 12f, ColHeaderHeight);
        var t = go.AddComponent<Text>();
        t.font = font;
        t.fontSize = 14;
        t.color = new Color(0.85f, 0.85f, 0.85f, 1f);
        t.alignment = align;
        t.fontStyle = FontStyle.Bold;
        t.text = text;
        t.raycastTarget = false;
        return x + width;
    }

    private static void CreateScrollArea(Transform parent, out ScrollRect scrollRect, out RectTransform content)
    {
        // 从 ColumnHeader 下方到底部
        var viewportGo = new GameObject("ScrollViewport");
        viewportGo.transform.SetParent(parent, worldPositionStays: false);
        var vRT = viewportGo.AddComponent<RectTransform>();
        vRT.anchorMin = new Vector2(0, 0);
        vRT.anchorMax = new Vector2(1, 1);
        vRT.offsetMin = Vector2.zero;
        vRT.offsetMax = new Vector2(0, -(HeaderHeight + SortBarHeight + ColHeaderHeight));

        var vImg = viewportGo.AddComponent<Image>();
        vImg.color = new Color(0f, 0f, 0f, 0.30f);
        vImg.raycastTarget = true;

        // 关键:视口必须挂 RectMask2D 做裁剪。没有它,滚动的行会溢出视口矩形,
        // 直接画到上方的 Header(顶栏)和列标题(描述栏)上面(v0.4.8 的覆盖 bug 根因)。
        viewportGo.AddComponent<RectMask2D>();
        _viewportRt = vRT;

        var contentGo = new GameObject("Content");
        contentGo.transform.SetParent(viewportGo.transform, worldPositionStays: false);
        var cRT = contentGo.AddComponent<RectTransform>();
        cRT.anchorMin = new Vector2(0, 1);
        cRT.anchorMax = new Vector2(0, 1);
        cRT.pivot = new Vector2(0, 1);
        cRT.anchoredPosition = Vector2.zero;
        cRT.sizeDelta = new Vector2(SongRowView.TotalWidth(), 1f);

        scrollRect = viewportGo.AddComponent<ScrollRect>();
        scrollRect.content = cRT;
        scrollRect.viewport = vRT;
        scrollRect.horizontal = false;
        scrollRect.vertical = true;
        scrollRect.movementType = ScrollRect.MovementType.Clamped;
        scrollRect.scrollSensitivity = 40f;

        content = cRT;
    }
}