using BetterSort.Data;
using BetterSort.Patches;
using BetterSort.Sort;
using Il2Cpp;
using Il2CppAssets.Scripts.PeroTools.Nice.Components;
using MuseDashMirror.UI;
using UnityEngine;
using UnityEngine.UI;

namespace BetterSort.UI;

/// <summary>
/// 选歌界面左侧的"歌曲信息窗"(v0.5,类似舞萌 DX 的选歌信息面板):
/// 展示 BetterSort 行数据的全部字段——曲名/曲包/档位/难度/md·moe 定数/
/// 达成率/分数/全球排名/FC·AP/BPM。
/// <para>
/// 数据来源:
/// </para>
/// <list type="bullet">
///   <item>侧边选歌器开着时:跟随鼠标 hover 的行(<see cref="SelectorWindow.HoveredSong"/>)</item>
///   <item>没有 hover 时:选歌界面当前选中曲目(游戏 FSV 的 selectItemIndex → m_StageShowMusicUids)</item>
/// </list>
/// 可见性由 <see cref="StageVisibility"/> 驱动(仅选歌列表界面)。所有 graphic
/// raycastTarget=false,绝不遮挡游戏本体的点击。
/// </summary>
internal static class SongInfoPanel
{
    private static GameObject? _canvasGo;
    private static GameObject? _panelGo;
    private static Image? _watermark;          // 曲绘背景水印(文字层之下)
    private static GameObject? _watermarkGo;
    private static string _watermarkUid = "";  // 水印当前显示的曲绘所属 uid
    private static GameObject? _hiddenClickGo; // 隐藏档时的透明热区(点一下恢复显示)
    private static Text? _titleText;
    private static Text? _creditText;   // 曲师/谱师一行
    private static Text? _packText;
    private static Text? _bucketText;
    private static Text? _mdText;
    private static Text? _moeText;
    private static Text? _scoreText;
    private static bool _initialized;

    // 内容只在曲目变化时重建(缓存上次显示的曲目与来源),避免每帧改文本
    private static string _lastUid = "";
    private static bool _lastWasHover;

    private const float PanelWidth = 330f;   // v0.6.1 按反馈缩小(原 400)
    // 高度按内容需要 560(10 行 ×40 + 标题区),低分辨率(≤720p)下 clamp 到 90% 屏高
    private const float PanelHeight = 560f;
    private const float Margin = 16f;

    // 面板横向位置(v0.6.3 按反馈:放在左侧封面与中央转盘之间的空带,框选位置 x≈452)
    private const float LeftOffset = 385f;   // v0.6.6 按反馈再稍微左移

    // Initialize 时算出的实际高度(受 90% 屏高 clamp),Footer 定位用它
    private static float actualHeight;

    private static readonly Color PanelBg = new(0.02f, 0.03f, 0.05f, 0.93f); // v0.6.6 调暗方便阅读
    private static readonly Color TitleColor = new(1f, 0.62f, 0.25f, 1f);
    private static readonly Color LabelColor = new(0.62f, 0.66f, 0.74f, 1f);
    private static readonly Color ValueColor = new(0.95f, 0.95f, 0.95f, 1f);
    private static readonly Color AccentColor = new(1f, 0.92f, 0.6f, 1f);
    private static readonly Color FcColor = new(0.40f, 0.85f, 1f, 1f);
    private static readonly Color ApColor = new(1f, 0.85f, 0.30f, 1f);
    private static readonly Color DimColor = new(0.55f, 0.55f, 0.55f, 1f);

    public static bool IsReady() => _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        try
        {
            // M14 修复:防御性清旧 canvas
            if (_canvasGo != null)
            {
                try { UnityEngine.Object.DestroyImmediate(_canvasGo); } catch { }
                _canvasGo = null;
            }

            _canvasGo = CanvasUtils.CreateOverlayCanvas("BetterSortInfoCanvas");
            if (_canvasGo == null) { MelonLogger.Warning("[BetterSort] SongInfoPanel: 创建 canvas 失败"); return; }
            var canvas = _canvasGo.GetComponent<Canvas>();
            if (canvas != null) canvas.sortingOrder = 31500; // 低于侧边栏 32000:侧边栏优先

            _panelGo = new GameObject("SongInfoPanel");
            _panelGo.transform.SetParent(_canvasGo.transform, worldPositionStays: false);
            var rt = _panelGo.AddComponent<RectTransform>();
            // 左侧空带垂直居中,稍微再左一点(v0.6.4 按反馈)
            rt.anchorMin = new Vector2(0, 0.5f);
            rt.anchorMax = new Vector2(0, 0.5f);
            rt.pivot = new Vector2(0, 0.5f);
            rt.anchoredPosition = new Vector2(LeftOffset, 0);
            // 实际高度在内容行创建后按内容底计算(见 Initialize 尾部)

            // 背景 + 点击轮换难度档(v0.6.4:点信息窗本身 = 大触→隐藏→弹幕→萌新→…轮换)。
            // 面板位于空白带,拦截这一小块点击是安全且符合预期的。
            var bg = _panelGo.AddComponent<Image>();
            bg.color = PanelBg;
            bg.raycastTarget = true;
            var bgBtn = _panelGo.AddComponent<Button>();
            bgBtn.targetGraphic = bg;
            System.Action cycleAction = () => { UiSelect.Deselect(); DifficultyBar.Cycle(); };
            bgBtn.onClick.AddListener(cycleAction);
            // colorMultiplier 必须 = 1:v0.6.4 曾设 0,tint 把背景乘成全透明(v0.6.5 背景消失的根因)。
            // tint 用白色系,bg.color(PanelBg)只被轻微调制
            bgBtn.colors = new ColorBlock
            {
                normalColor      = Color.white,
                highlightedColor = new Color(1.12f, 1.12f, 1.12f, 1f), // hover 微亮提示可点
                pressedColor     = new Color(0.88f, 0.88f, 0.88f, 1f),
                selectedColor    = Color.white,
                disabledColor    = Color.white,
                colorMultiplier  = 1f,
                fadeDuration     = 0.05f,
            };

            // 曲绘背景水印(v0.5.1):铺面板上半部,半透明,置于全部文字之下。
            // sprite 由 CoverArtProvider 从游戏已渲染 cell 借用,拿不到就隐藏。
            var wmGo = new GameObject("CoverWatermark");
            wmGo.transform.SetParent(_panelGo.transform, worldPositionStays: false);
            var wmRt = wmGo.AddComponent<RectTransform>();
            wmRt.anchorMin = new Vector2(0, 1);
            wmRt.anchorMax = new Vector2(1, 1);
            wmRt.pivot = new Vector2(0.5f, 1);
            wmRt.anchoredPosition = Vector2.zero;
            wmRt.sizeDelta = new Vector2(0, 300);
            var wm = wmGo.AddComponent<Image>();
            wm.color = new Color(1f, 1f, 1f, 0.22f); // 淡淡地垫在深底上
            wm.raycastTarget = false;
            wm.preserveAspect = true; // 封面比例不走形,且永远内缩于水印矩形,无需额外裁剪
            _watermark = wm;
            _watermarkGo = wmGo;
            _watermarkUid = "";

            var font = SortIndicator.GetCjkFontOrDefault();

            // 曲名大标题(自动缩字适配两行)
            _titleText = AddText(_panelGo.transform, font, "Title", 24, FontStyle.Bold, TitleColor,
                new Vector2(16, -12), new Vector2(PanelWidth - 32, 56), TextAnchor.UpperLeft, autoShrink: true);

            // 曲师 / 谱师(v0.6.4):一行,过长自动缩字
            _creditText = AddText(_panelGo.transform, font, "Credits", 13, FontStyle.Normal, LabelColor,
                new Vector2(16, -70), new Vector2(PanelWidth - 32, 22), TextAnchor.UpperLeft, autoShrink: true);

            // 曲包副标题
            _packText = AddText(_panelGo.transform, font, "Pack", 14, FontStyle.Normal, LabelColor,
                new Vector2(16, -94), new Vector2(PanelWidth - 32, 24), TextAnchor.UpperLeft);

            // 数据行(v0.6.23 重排):正好 4 行,每行标签 + 3 段值(>> 与 | 分隔)
            // 旧行(md分数/moe分数/b50/达成率单列/全球排名单列/FC-AP 单列/BPM)已并入这 4 行,不再创建
            float y = -124f;
            _bucketText = AddDataRow(_panelGo.transform, font, "达成率", ref y);
            _mdText     = AddDataRow(_panelGo.transform, font, "md 定数", ref y);
            _moeText    = AddDataRow(_panelGo.transform, font, "moe 定数", ref y);
            _scoreText  = AddDataRow(_panelGo.transform, font, "分数", ref y);

            // 面板实际高度按 4 行内容计算(旧行删除后内容底上移)
            var contentBottom = -y;
            var actualH = System.Math.Max(320f, contentBottom + 20f);
            actualHeight = System.Math.Min(actualH, 0.9f * Screen.height);
            rt.sizeDelta = new Vector2(PanelWidth, actualHeight);

            // 隐藏档热区(v0.6.9):信息窗隐藏时,原位置一个小热区(带提示),
            // 点一下 = Cycle 从"隐藏窗"回到"萌新"。非隐藏态不激活。
            _hiddenClickGo = new GameObject("HiddenClickZone");
            _hiddenClickGo.transform.SetParent(_canvasGo.transform, worldPositionStays: false);
            var hcRt = _hiddenClickGo.AddComponent<RectTransform>();
            hcRt.anchorMin = new Vector2(0, 0.5f);
            hcRt.anchorMax = new Vector2(0, 0.5f);
            hcRt.pivot = new Vector2(0.5f, 0.5f);
            hcRt.anchoredPosition = new Vector2(LeftOffset + PanelWidth / 2, 0);
            hcRt.sizeDelta = new Vector2(140, 44); // 小热区(v0.6.9 按反馈缩小)
            var hcImg = _hiddenClickGo.AddComponent<Image>();
            hcImg.color = new Color(0.02f, 0.03f, 0.05f, 0.55f); // 半透明小底 + 提示
            hcImg.raycastTarget = true;
            var hcBtn = _hiddenClickGo.AddComponent<Button>();
            hcBtn.targetGraphic = hcImg;
            System.Action hcAction = () => { UiSelect.Deselect(); DifficultyBar.Cycle(); }; // 隐藏态 Cycle = 回到萌新
            hcBtn.onClick.AddListener(hcAction);
            var hcFont = SortIndicator.GetCjkFontOrDefault();
            var hcHint = AddText(_hiddenClickGo.transform, hcFont, "Hint", 12, FontStyle.Normal, DimColor,
                new Vector2(6, -8), new Vector2(128, 28), TextAnchor.MiddleCenter, autoShrink: true);
            hcHint.text = "已隐藏 · 点击恢复";
            _hiddenClickGo.SetActive(false);

            _canvasGo.SetActive(false);
            _initialized = true;
            MelonLogger.Msg("[BetterSort] 歌曲信息窗已就绪(选歌列表左侧,hover 跟随)");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SongInfoPanel 初始化失败:{ex.Message}\n{ex.StackTrace}");
            Cleanup();
        }
    }

    private static Text AddDataRow(Transform parent, Font font, string label, ref float y)
    {
        var rowH = 40f;
        // 标签文字必须显式赋值:AddText 的第三参只是 GameObject 名,不设 text
        // (v0.6.0 的"信息窗只有数字没有标识"就是这个:标签 Text 建了但 text 为空)
        var lbl = AddText(parent, font, "L_" + label, 14, FontStyle.Normal, LabelColor,
            new Vector2(14, y - rowH + 8), new Vector2(128, 26), TextAnchor.MiddleLeft);
        lbl.text = label;
        var value = AddText(parent, font, "V_" + label, 16, FontStyle.Bold, ValueColor,
            new Vector2(158, y - rowH + 5), new Vector2(PanelWidth - 168, 30), TextAnchor.MiddleRight);
        y -= rowH;
        return value;
    }

    private static Text AddText(Transform parent, Font font, string name, int size, FontStyle style, Color color,
        Vector2 pos, Vector2 sizeDelta, TextAnchor anchor, bool autoShrink = false)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1);
        rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 1);
        rt.anchoredPosition = pos;
        rt.sizeDelta = sizeDelta;

        var t = go.AddComponent<Text>();
        t.font = font;
        t.fontSize = size;
        t.fontStyle = style;
        t.color = color;
        t.alignment = anchor;
        t.raycastTarget = false;
        t.supportRichText = false;
        t.horizontalOverflow = HorizontalWrapMode.Wrap;
        t.verticalOverflow = VerticalWrapMode.Truncate;
        if (autoShrink)
        {
            // 长内容自动缩小而不是溢出面板。
            // 标题等 size=24 的行:min 14, max size;曲师等 size=13 的小行:min 必须 ≤ size 否则
            // resizeTextForBestFit 不会缩小(已小于最小值,被视为不可再缩)
            t.resizeTextForBestFit = true;
            t.resizeTextMinSize = System.Math.Min(8, size);
            t.resizeTextMaxSize = size;
        }
        return t;
    }

    /// <summary>每帧驱动(Main.OnUpdate):显隐 + 内容刷新(曲目变化时才改文本)。</summary>
    public static void Tick()
    {
        if (!_initialized || _canvasGo == null) return;
        try
        {
            // 消费后台线程请求的失效(曲包名/moe 排名 HTTP 续延):在主线程帧首统一执行,
            // 与本帧稍后的 EnsureB50 分帧计算互不交叠
            if (_invalidateRequested)
            {
                _invalidateRequested = false;
                Invalidate();
            }
            var now = Environment.TickCount64 / 1000.0;
            // canvas 跟随"在选歌列表界面";面板与隐藏热区各自按档位切换
            // (热区是 canvas 子物体,canvas 不能随隐藏态一起关,否则热区也失效)
            var listVisible = StageVisibility.IsSongListVisible;
            var hidden = DifficultyBar.IsHidden;
            // 随机占位("?")曲:信息窗没有内容可展示,热区也不显示。
            // 信号用游戏自己的 PlayRandomMusic hook(RandomSelectionTracker)——
            // FSV.selectItemIndex 在选中随机卡时停留在上一首真实歌曲,反查不可靠
            var randomCurrent = listVisible && Patches.RandomSelectionTracker.RandomSelected;
            if (_hiddenClickGo != null)
            {
                var hcVisible = listVisible && hidden && !randomCurrent;
                if (_hiddenClickGo.activeSelf != hcVisible) _hiddenClickGo.SetActive(hcVisible);
            }
            if (_panelGo != null)
            {
                // 当前曲目是随机占位("?")时也隐藏:信息窗没有可展示的内容
                var panelVisible = listVisible && !hidden && !randomCurrent;
                if (_panelGo.activeSelf != panelVisible) _panelGo.SetActive(panelVisible);
            }
            // v0.6.20 修随机曲"骨架残留":水印是 _panelGo 的子物体,父 SetActive(false)
            // 不会联动子物体,水印在 panel 隐藏后仍 active 显示。强制同步隐藏。
            // v0.6.33(P1 审查#2):只保留"隐藏方向"的强制同步——旧版每帧把水印按
            // 可见态强行点亮,会把 UpdateWatermark 有意隐藏的"没借到曲绘"状态复活:
            // Image 里残留上一首歌的旧曲绘(张冠李戴),且三条 0.5s 借图重试路径全部以
            // activeSelf==false 为前提,复活后重试永久短路。点亮交还 UpdateWatermark 管理。
            // P1-5 防御:Unity GameObject fake-null 走 C# != null 检查会过,
            // 但访问 activeSelf 进 native 抛 MissingReferenceException(场景切走、对象销毁时发生)
            if (_watermarkGo != null && _watermarkGo)
            {
                if (_watermarkGo.activeSelf && (!listVisible || hidden || randomCurrent))
                    _watermarkGo.SetActive(false);
            }
            if (_canvasGo == null) return;
            if (_canvasGo.activeSelf != listVisible) _canvasGo.SetActive(listVisible);
            // 隐藏态/随机曲:面板已关,内容刷新/hover/水印扫描全部跳过(纯浪费)
            if (!listVisible || hidden || randomCurrent) return;

            // b50 位次表:未就绪时分帧计算(每帧 60 首,不卡)
            EnsureB50();

            var hoverSong = SelectorWindow.IsOpen ? SelectorWindow.HoveredSong : null;
            if (hoverSong != null)
            {
                // hover 展示数据与 b50 名次同档(v0.6.28 审计修复;v0.6.36 名次改全局
                // 后仍成立:名次键是 (uid, 展示档)):hoverSong 的定数/分数来自
                // "行内档位"(筛选范围内最佳成绩档),而信息窗按锁定档展示——直接混用
                // 会出现"大触的定数配萌新的 #N"。按信息窗锁定档重建,
                // 与点选路径(BuildCurrentSong)同源;重建失败(对象暂失效)退回原始行数据。
                var displaySong = BuildCurrentSong(hoverSong.Uid) ?? hoverSong;
                // 难度档切换(Invalidate)在 hover 期间也要生效:清 _lastUid 让
                // ShowSong 的同曲早退放行(审计 MEDIUM 修复:v0.6.12 hover 时切档不刷新)
                if (_invalidateContent) _lastUid = "";
                ShowSong(displaySong, isHover: true);
                _invalidateContent = false;
                // hover 的歌不在游戏已渲染 cell 范围内时没有曲绘:低频强制重扫,
                // 玩家滚动侧边栏/游戏列表后 cell 会出现(每 0.5 秒试一次)。
                // M3 修复:首次 hover(换曲时 _watermarkUid 不等于当前 uid)立即试一次,
                // 而不是等到 0.5 秒后。后续每 0.5 秒一次,避免每帧都重建 _map 浪费。
                if (_watermarkGo != null && _watermarkGo && !_watermarkGo.activeSelf &&
                    hoverSong.Uid != _watermarkHoverUid)
                {
                    // 换到新歌:立即设节流起点,先试一次(forceScan),下一帧起 0.5 秒间隔
                    _lastHoverWmRetry = now;
                    _watermarkHoverUid = hoverSong.Uid;
                    UpdateWatermark(hoverSong.Uid, forceScan: true);
                }
                else if (_watermarkGo != null && _watermarkGo && !_watermarkGo.activeSelf &&
                    now - _lastHoverWmRetry > 0.5)
                {
                    _lastHoverWmRetry = now;
                    UpdateWatermark(hoverSong.Uid, forceScan: true);
                }
                return;
            }
            // 没 hover 时清掉 watermark hover 跟踪,下次 hover 新歌时能立即重试
            _watermarkHoverUid = "";

            var uid = GetCurrentUidRaw();
            if (uid == null)
            {
                // 拿不到当前曲目(列表空/FSV 未就绪):清空显示
                if (_lastUid != "") ClearContent();
                return;
            }
            // 曲目没变就不重建(BuildSongInfo 要查成绩库,别每帧跑);
            // _invalidateContent 由 ScoreRepository.Refresh 通知(打完歌成绩可能变化)
            if (uid == _lastUid && !_lastWasHover && !_invalidateContent)
            {
                // 水印曾因"游戏还没渲染该 cell"而隐藏时,低频重试借图
                // (玩家停在歌上滚动列表,cell 迟早出现;每 0.5 秒试一次)
                if (_lastUid != "" && _watermarkGo != null && _watermarkGo && !_watermarkGo.activeSelf &&
                    now - _lastWatermarkRetry > 0.5)
                {
                    _lastWatermarkRetry = now;
                    UpdateWatermark(_lastUid, forceScan: true);
                }
                return;
            }
            _invalidateContent = false;
            // 难度档切换时 uid 可能没变,清掉 _lastUid 让 ShowSong 不被同曲早退吞掉
            var prevUid = _lastUid;
            _lastUid = "";
            var song = BuildCurrentSong(uid);
            if (song == null)
            {
                // prevUid 判断(审计 L2 修复:原代码判刚被清空的 _lastUid,死代码)
                if (prevUid != "") ClearContent();
                return;
            }
            ShowSong(song, isHover: false);
        }
        catch
        {
            // 场景切换瞬间游戏对象可能失效,下一帧重试
        }
    }

    // 成绩刷新后置位:同 UID 的新成绩(打完歌回选曲)也要刷进面板。
    // 静态字段:SongInfoPanel 全静态,不存在多实例。
    private static bool _invalidateContent;

    // 水印重试节流(Environment.TickCount64 秒值)
    private static double _lastWatermarkRetry = -10;
    // hover 分支的水印重试节流
    private static double _lastHoverWmRetry = -10;
    // M3 修复:hover 当前正在尝试的水印 uid;换歌时立即重试,不再等 0.5 秒
    private static string _watermarkHoverUid = "";

    // ── b50 位次(v0.6.14 新增,v0.6.25 改全量,v0.6.36 改全局)──
    // "当前展示档谱面的实绩,在玩家全部已打谱面里的全局名次":按实际获得定数
    // ((a-a²+a⁴)×定数)对**全难度档 + Euterpe 自定义谱**的已打谱面降序取全量名次
    // ——与罗卜子/Euterpe 网站、musedash.moe 玩家页同口径(谱面粒度:同一首歌的
    // 大触/隐藏各算一条,自定义谱按 manifest 定数参评 md 榜)。不再截断前 50,
    // 位次任意深度可显示,信息窗只对前 50 加强调色。分帧计算(每帧 60 首),
    // 避免一帧全量 BuildSongInfo 的尖峰;SongInfo 按 (uid,档位) 记忆化。
    private static Dictionary<(string Uid, int Bucket), (int Md, int Moe)>? _b50Pos;
    private static bool _b50Done;
    private static List<string>? _b50Pending;
    // 游标按"已处理的 pending 条目数"推进——不能用 _b50Scores.Count 当游标:
    // 未打的歌不入库,窗口内连续未打会让游标原地打转,收尾条件还会提前触发
    private static int _b50Cursor;
    private static readonly List<(string Uid, int Bucket, float Md, float Moe)> _b50Scores = new();

    private static void InvalidateB50()
    {
        _b50Pos = null;
        _b50Done = false;
        _b50Pending = null;
        _b50Cursor = 0;
        _b50Scores.Clear();
    }

    /// <summary>
    /// b50 计算收尾(算完或放弃)统一走这里。v0.6.28 修复"打完歌回选曲后 md/moe 排名
    /// 一直是 …":Invalidate 清表后,首帧渲染(占位 …)先于分帧计算完成,而算完后没有任何
    /// 事件通知渲染层——同曲早退让 … 占位一直挂着,直到玩家切歌触发 uid 变化才重画。
    /// 这里置 _invalidateContent,让同一帧 Tick 的后半段立即重画,把占位换成最终名次。
    /// </summary>
    private static void MarkB50Done()
    {
        if (_b50Done) return; // 假就绪重试路径(done=true 但 pos=null)不重复触发重画
        _b50Done = true;
        _invalidateContent = true;
    }

    /// <summary>Tick 驱动:确保全局 b50 位次表就绪;未就绪时分帧计算。</summary>
    private static void EnsureB50()
    {
        // P1-3:done 必须有有效 _b50Pos 才算真就绪——曲库空表会走 _b50Done=true
        // 但 _b50Pos=null 的假就绪,必须可重算
        if (_b50Done && _b50Pos != null) return;

        // 开始:收集曲库 uid 快照(Il2Cpp 字典不能跨帧枚举,先拍平)。
        // 曲库对象两个阶段(快照收集 + 分帧计算)同帧内共用一次获取
        var mgr = MusicTagManager.instance;
        var dbm = mgr?.m_DbMusicTag;
        var all = dbm?.m_AllMusicInfo;
        if (mgr == null || dbm == null) { MarkB50Done(); return; }
        if (_b50Pending == null)
        {
            _b50Scores.Clear();
            try
            {
                // 曲库尚未填充(Count=0)时不能标完成:空表假就绪会让排名永远 "—",
                // 留 false 下帧重试(PnlStage 可见基本不可能走到这,纯防御)
                if (all == null || all.Count == 0) return;
                _b50Pending = new List<string>(all.Count);
                foreach (var kv in all)
                {
                    var uid = kv.Key;
                    if (string.IsNullOrEmpty(uid)) continue;
                    _b50Pending.Add(uid);
                }
            }
            catch
            {
                MarkB50Done();
                return;
            }
        }

        // 分帧计算:每帧处理 60 首,每首扫全部难度档(全局口径 v0.6.36:大触/隐藏等
        // 各档已打谱面都是独立参评条目,和罗卜子/Euterpe 网站一致)。
        // 旧版(v0.6.23-)用 _b50Scores.Count 当游标且收尾条件 "_b50Scores.Count < end"
        // 在窗口内有任何一首未打的歌时立即成立——位次表只基于前 60 首里的已打子集
        // 就"完成"。现在游标独立推进,只在扫完全部条目后收尾。
        var end = System.Math.Min(_b50Pending.Count, _b50Cursor + 60);
        if (all == null) { MarkB50Done(); return; } // 曲库对象中途失效(防御,理论同帧不会)
        for (var i = _b50Cursor; i < end; i++)
        {
            // 单条容错(v0.6.28 审计修复):某条 uid 的 interop 读抛异常(对象中途失效等)
            // 只跳过该条。旧版整体 catch 后 MarkB50Done,_b50Pos 保持 null,
            // 全部歌的名次显示 "—" 直到下次 Invalidate——单点故障被放大成整表不可用。
            try
            {
                var uid = _b50Pending[i];
                if (!all.TryGetValue(uid, out var info) || info == null) continue;
                for (var b = 0; b <= (int)DifficultyBucket.Danmaku; b++)
                {
                    var bucket = (DifficultyBucket)b;
                    // 该档没谱面的歌不可能有条目,直接跳过
                    if (SortPatch.LevelOf(info, bucket) <= 0) continue;
                    var song = SortPatch.BuildSongInfoForBucket(uid, info, bucket);
                    if (!song.HasAccuracy) continue; // 没打过的档不参评
                    _b50Scores.Add((uid, b, song.MdScore, song.MoeScore));
                }
            }
            catch { /* 本条无法计算,不进 b50 表 */ }
        }
        _b50Cursor = end;

        if (_b50Cursor >= _b50Pending.Count)
        {
            // Euterpe 自定义谱(v0.6.36):罗卜子把自定义谱与原版谱面混在一个榜里,
            // md 全局名次要含自定义谱成绩(实绩 = 同公式 × manifest 定数);
            // musedash.moe 不收自定义谱,Moe 恒 0 自动不进 moe 榜。
            // 同 (uid,档) 游戏库里已有条目时取更优,不重复计数
            foreach (var c in Data.EuterpeChartRepository.CollectEntries())
            {
                var a = System.Math.Clamp(c.Accuracy / 100f, 0f, 1f);
                var md = (a - a * a + a * a * a * a) * c.Rating;
                var merged = false;
                for (var i = 0; i < _b50Scores.Count; i++)
                {
                    if (_b50Scores[i].Uid != c.Uid || _b50Scores[i].Bucket != c.Bucket) continue;
                    if (md > _b50Scores[i].Md) _b50Scores[i] = (c.Uid, c.Bucket, md, 0f);
                    merged = true;
                    break;
                }
                if (!merged) _b50Scores.Add((c.Uid, c.Bucket, md, 0f));
            }

            // 全部算完:两个定数系统各排一次全量名次(v0.6.25 起不截断前 50,
            // 位次表覆盖所有打过的谱面;前 50 强调色,51+ 正常色,见 ShowSong)。
            // ThenBy(uid/bucket):并列分值给稳定名次,跨会话可复现。
            // moe 参评集合对齐 musedash.moe(v0.6.36):moe 只收录上传到其榜单的成绩
            // (跨平台/早期记录不在),按本地全量排名次会普遍偏小;moe 数据未就绪时
            // 退化为不过滤的近似值
            var moeHasData = Data.MoeRankRepository.HasAnyData;
            var pos = new Dictionary<(string, int), (int, int)>(_b50Scores.Count);
            var byMd = _b50Scores.Where(s => s.Md > 0)
                .OrderByDescending(s => s.Md).ThenBy(s => s.Uid).ThenBy(s => s.Bucket).ToList();
            for (var i = 0; i < byMd.Count; i++) pos[(byMd[i].Uid, byMd[i].Bucket)] = (i + 1, 0);
            var byMoe = _b50Scores
                .Where(s => s.Moe > 0 && (!moeHasData || Data.MoeRankRepository.HasRecord(s.Uid, s.Bucket)))
                .OrderByDescending(s => s.Moe).ThenBy(s => s.Uid).ThenBy(s => s.Bucket).ToList();
            for (var i = 0; i < byMoe.Count; i++)
            {
                var old = pos.TryGetValue((byMoe[i].Uid, byMoe[i].Bucket), out var v) ? v.Item1 : 0;
                pos[(byMoe[i].Uid, byMoe[i].Bucket)] = (old, i + 1);
            }
            _b50Pos = pos;
            MarkB50Done(); // 完成即置 _invalidateContent:同帧后半段重画,替换 "…" 占位
            _b50Pending = null;
        }
    }

    /// <summary>成绩库刷新后调用(SelectorWindow.Open / Main 场景进入),让信息窗强制重读当前曲数据。</summary>
    public static void Invalidate()
    {
        _invalidateContent = true;
        // 成绩变化后 b50 位次也要重算(下个 EnsureB50 周期分帧进行)
        InvalidateB50();
    }

    // 后台线程(HTTP 续延)请求的失效标志。Invalidate 会无同步地清 _b50* 状态,
    // 而那些状态正被主线程 EnsureB50 分帧读写——后台续延直接调它是数据竞争
    // (v0.6.28 审计修复:Main 的曲包名/moe 排名 ContinueWith 改走这里)。
    private static volatile bool _invalidateRequested;

    /// <summary>
    /// 线程安全版失效:供线程池续延(HTTP 回调)调用。只置 volatile 标志,
    /// 由主线程 <see cref="Tick"/> 在帧首消费后再执行真正的 Invalidate,
    /// 保证与 EnsureB50 的分帧计算在时序上互不交叠。
    /// </summary>
    public static void InvalidateFromBackground()
    {
        _invalidateRequested = true;
    }

    /// <summary>游戏当前选中曲目 UID:FSV.selectItemIndex → m_StageShowMusicUids。</summary>
    private static string? GetCurrentUidRaw()
    {
        try
        {
            var stage = StageVisibility.Stage;
            // 不能用 ?.:Il2Cpp 对象销毁后是 fake-null,?. 的托管判空绕过 Unity 语义
            if (stage == null) return null;
            var fsv = stage.musicFancyScrollView;
            if (fsv == null) return null;
            var idx = fsv.selectItemIndex;
            if (idx < 0) return null;

            var mgr = MusicTagManager.instance;
            if (mgr == null) return null;
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) return null;
            var uids = dbm.m_StageShowMusicUids;
            if (uids == null || idx >= uids.Count) return null;

            var uid = uids[idx];
            if (string.IsNullOrEmpty(uid)) return null;
            // Random 占位条目没有信息可展示:保持上次内容。
            // v0.6.28:判定走分类缓存——Tick 无 hover 时每帧都进这里,
            // 旧版每帧都读 info.name/info.bpm(interop 字符串 marshal)纯浪费
            var all = dbm.m_AllMusicInfo;
            if (all != null && (!all.TryGetValue(uid, out var info) ||
                                SortPatch.IsRandomSongCached(info, uid))) return null;
            return uid;
        }
        catch
        {
            return null;
        }
    }

    private static SongInfo? BuildCurrentSong(string uid)
    {
        try
        {
            var mgr = MusicTagManager.instance;
            if (mgr == null) return null;
            var dbm = mgr.m_DbMusicTag;
            if (dbm == null) return null;
            var all = dbm.m_AllMusicInfo;
            if (all == null || !all.TryGetValue(uid, out var info) || info == null) return null;
            // v0.6.4:信息窗难度档由左下角难度条控制(默认大触),锁定显示该档;
            // 该档没有谱面时返回全 "—" 的空行(Tick 已保证非隐藏态,这里 ?? 兜编译)
            return SortPatch.BuildSongInfoForBucket(uid, info, DifficultyBar.SelectedBucket ?? DifficultyBucket.Master);
        }
        catch
        {
            return null;
        }
    }

    private static void ShowSong(SongInfo song, bool isHover)
    {
        // Random 占位行不该出现在 hover 里,但稳妥起见兜一层
        // M4 修复:难度档切换 / 成绩刷新(Invalidate)在 hover 期间已走到 Tick 里
        // 把 _lastUid 清空 + _invalidateContent=true,但 ShowSong 早退只看 _lastUid
        // _lastWasHover 两个状态;同 uid hover 早退会丢掉这次 invalidate。守卫加
        // _invalidateContent,使其放行重画。
        if (isHover && _lastUid == song.Uid && _lastWasHover && !_invalidateContent) return;
        if (!isHover && _lastUid == song.Uid && !_lastWasHover) return;

        _lastUid = song.Uid;
        _lastWasHover = isHover;
        UpdateWatermark(song.Uid);

        if (_titleText != null) _titleText.text = song.Name;
        if (_packText != null)
        {
            var pack = string.IsNullOrEmpty(song.PackName) ? $"曲包 {song.PackUid}" : song.PackName;
            // 曲包名旁带曲目 UID(v0.6.15 按反馈,如 "基础包 · 0-48")
            _packText.text = string.IsNullOrEmpty(song.Uid) ? pack : $"{pack}  ·  {song.Uid}";
        }
        // v0.6.19 新版信息窗布局:4 行(达成率 / md 定数 / moe 定数 / 分数),
        // 每行 3 段用 | 分隔;BPM 合并到曲师/谱师/UID 一行,Footer 删除
        if (_bucketText != null)
        {
            // 达成率行:档位 + Lv | 达成率%(无数据时 —)
            var lv = SongRowView.FormatLevel(song.Level);
            var bucketStr = lv == "—"
                ? SongRowView.FormatBucket(song.Bucket)
                : $"{SongRowView.FormatBucket(song.Bucket)} Lv.{lv}";
            _bucketText.text = $"{bucketStr} | {SongRowView.FormatAchievement(song.BestAccuracy)}";
            _bucketText.color = AccentColor;
        }
        if (_mdText != null)
        {
            // md 定数行:md定数 | md分数 | md 全局名次(前 50 强调色,51+ 正常色)。
            // v0.6.36:名次键是 (uid, 展示档)——同一首歌切档看的是对应谱面条目的名次
            var md = SongRowView.FormatMd(song.MdRating);
            var mdScore = SongRowView.FormatScore_(song.MdScore, "0.00");
            string mdRankStr;
            if (_b50Done && _b50Pos != null && _b50Pos.TryGetValue((song.Uid, (int)song.Bucket), out var b50md) && b50md.Item1 > 0)
            {
                mdRankStr = $"#{b50md.Item1}";
                _mdText.color = b50md.Item1 <= 50 ? AccentColor : ValueColor;
            }
            else
            {
                mdRankStr = _b50Done ? "—" : "…";
                _mdText.color = song.MdScore > 0 ? ValueColor : DimColor;
            }
            _mdText.text = $"{md} >> {mdScore} {mdRankStr}";
        }
        if (_moeText != null)
        {
            // moe 定数行:moe定数 | moe分数 | moe 全局名次(同 md 口径,不含自定义谱)
            var moe = SongRowView.FormatMoe(song.MoeRating);
            var moeScore = SongRowView.FormatScore_(song.MoeScore, "0.00");
            string moeRankStr;
            if (_b50Done && _b50Pos != null && _b50Pos.TryGetValue((song.Uid, (int)song.Bucket), out var b50moe) && b50moe.Item2 > 0)
            {
                moeRankStr = $"#{b50moe.Item2}";
                _moeText.color = b50moe.Item2 <= 50 ? AccentColor : ValueColor;
            }
            else
            {
                moeRankStr = _b50Done ? "—" : "…";
                _moeText.color = song.MoeScore > 0 ? ValueColor : DimColor;
            }
            _moeText.text = $"{moe} >> {moeScore} {moeRankStr}";
        }
        if (_scoreText != null)
        {
            // 分数行:分数 | 排行榜排名 | FC/AP
            // 排名已由 SortPatch.LeaderboardRankOf 统一(moe 全量接口优先,运行时缓存兜底)
            var scoreStr = SongRowView.FormatScore(song.BestScore);
            var rankStr = SongRowView.FormatRank(song.LeaderboardRank);
            string comboStr;
            if (song.IsAllPerfect) { comboStr = "AP"; }
            else if (song.IsFullCombo) { comboStr = "FC"; }
            else { comboStr = "—"; }
            _scoreText.text = $"{scoreStr} | {rankStr} | {comboStr}";
            _scoreText.color = song.HasScore ? ValueColor : DimColor;
        }
        // 曲师/谱师/UID 行(v0.6.19):BPM 附加在末尾
        if (_creditText != null)
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(song.Author)) parts.Add("曲师 " + song.Author);
            if (!string.IsNullOrWhiteSpace(song.LevelDesigner)) parts.Add("谱师 " + song.LevelDesigner);
            if (song.Bpm > 0) parts.Add("BPM " + song.Bpm);
            _creditText.text = parts.Count > 0 ? string.Join("  ·  ", parts) : song.Uid;
        }
    }

    /// <summary>
    /// 刷新曲绘水印:从游戏已渲染 cell 借 sprite;拿不到(hover 了未渲染的歌)就隐藏,
    /// 不保留旧图——旧图会让"预览"显示错误封面。
    /// </summary>
    private static void UpdateWatermark(string uid, bool forceScan = false)
    {
        if (_watermark == null || _watermarkGo == null) return;
        try
        {
            if (!forceScan && uid == _watermarkUid && _watermarkGo.activeSelf) return;
            // 首次显示某首歌(换曲/hover 到新行)时强制重扫一次 cell:
            // FSV 可能刚把该歌渲染出来,旧缓存里还没有(解决"要过一遍才有图")
            var sp = CoverArtProvider.TryGetSprite(uid, force: forceScan || uid != _watermarkUid);
            if (sp == null)
            {
                if (_watermarkGo.activeSelf) _watermarkGo.SetActive(false);
                // v0.6.33(审查 P1#2):连带清掉 Image 上的旧 sprite——只隐藏不清图,
                // 水印一旦被其它路径点亮,显示的还是上一首歌的曲绘
                _watermark.sprite = null;
                _watermarkUid = "";
                return;
            }
            _watermark.sprite = sp;
            _watermarkGo.SetActive(true);
            _watermarkUid = uid;
        }
        catch
        {
            // sprite 借用失败按无图处理(顺带清残留旧图,同上)
            try
            {
                if (_watermarkGo.activeSelf) _watermarkGo.SetActive(false);
                _watermark.sprite = null;
                _watermarkUid = "";
            }
            catch { }
        }
    }

    private static void ClearContent()
    {
        _lastUid = "";
        _lastWasHover = false;
        if (_titleText != null) _titleText.text = "";
        if (_creditText != null) _creditText.text = "";
        if (_packText != null) _packText.text = "";
        if (_bucketText != null) _bucketText.text = "";
        if (_mdText != null) _mdText.text = "";
        if (_moeText != null) _moeText.text = "";
        if (_scoreText != null) _scoreText.text = "";
        if (_watermarkGo != null && _watermarkGo && _watermarkGo.activeSelf) _watermarkGo.SetActive(false);
        _watermarkUid = "";
        _watermarkHoverUid = "";
    }

    public static void Cleanup()
    {
        if (_canvasGo != null) UnityEngine.Object.Destroy(_canvasGo);
        _canvasGo = null;
        _panelGo = null;
        _hiddenClickGo = null;
        _watermark = null;
        _watermarkGo = null;
        _watermarkUid = "";
        actualHeight = 0f;
        _titleText = null;
        _creditText = null;
        _packText = null;
        _bucketText = null;
        _mdText = null;
        _moeText = null;
        _scoreText = null;
        _lastUid = "";
        _lastWasHover = false;
        _watermarkHoverUid = "";
        _initialized = false;
    }
}
