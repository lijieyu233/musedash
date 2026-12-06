using BetterSort.Sort;
using MuseDashMirror.UI;
using UnityEngine;
using UnityEngine.UI;

namespace BetterSort.UI;

/// <summary>
/// 底部横向平铺的排序按钮条(v0.6.2 按反馈从竖排改横排,位置在底部中偏右的空白区):
/// <list type="bullet">
///   <item>默认 / 完成度 / md定数 / md分数 / moe定数 / moe分数 + 展开进侧边栏</item>
/// </list>
/// 点排序模式 = 设置 SortMode + 对当前游戏列表原地重排(不重建、不碰筛选)。
/// 当前模式橙色高亮。可见性同信息窗:仅选歌列表界面,详情页/主菜单自动隐藏。
/// </summary>
internal static class SortPopupMenu
{
    private static GameObject? _canvasGo;
    private static RectTransform? _panelRt;
    private static readonly SortMode[] _modes =
    {
        SortMode.Default,
        SortMode.Achievement,
        SortMode.MdScore,
        SortMode.Mdb50,
        SortMode.MoeScore,
        SortMode.Moeb50,
    };
    private static readonly string[] _modeLabels = { "默认", "准确度", "md分数", "md定数", "moe分数", "moe定数" };

    private static bool _initialized;

    private const float ItemWidth = 84f;
    private const float ItemHeight = 46f;
    private const float Spacing = 6f;
    private const float Margin = 16f;

    private static readonly Color BgNormal   = new(0.16f, 0.18f, 0.26f, 0.92f);
    private static readonly Color BgHover    = new(0.30f, 0.36f, 0.50f, 0.95f);
    private static readonly Color BgSelected = new(0.95f, 0.55f, 0.20f, 1f);

    public static bool IsReady() => _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        try
        {
            // M14 修复:防御性清旧 canvas(同 SelectorWindow 注释)
            if (_canvasGo != null)
            {
                try { UnityEngine.Object.DestroyImmediate(_canvasGo); } catch { }
                _canvasGo = null;
            }

            _canvasGo = CanvasUtils.CreateOverlayCanvas("BetterSortSortBarCanvas");
            if (_canvasGo == null) { MelonLogger.Warning("[BetterSort] SortPopupMenu: 创建 canvas 失败"); return; }
            var canvas = _canvasGo.GetComponent<Canvas>();
            if (canvas != null) canvas.sortingOrder = 34000; // 高于侧边栏 32000

            var panelGo = new GameObject("SortBarPanel");
            panelGo.transform.SetParent(_canvasGo.transform, worldPositionStays: false);
            var rt = panelGo.AddComponent<RectTransform>();
            // 右下角锚定,横向平铺
            rt.anchorMin = new Vector2(1, 0);
            rt.anchorMax = new Vector2(1, 0);
            rt.pivot = new Vector2(1, 0);
            rt.anchoredPosition = new Vector2(-Margin, Margin);
            var itemCount = _modes.Length + (SettingManager.UseSelectorWindow ? 1 : 0);

            var bg = panelGo.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.10f, 0.92f);
            bg.raycastTarget = true;

            var font = SortIndicator.GetCjkFontOrDefault();

            // 模式按钮从左往右排(v0.6.3 起的顺序:默认/完成度/md分数/md定数/
            // moe分数/moe定数),展开按钮在最右。索引 i 的按钮 x = Margin + i*(w+gap)
            for (var i = 0; i < _modes.Length; i++)
            {
                // 闭包必须拷贝循环变量(v0.5.1 教训:for 的 i 跨迭代共享)
                var modeCopy = _modes[i];
                CreateMenuButton(panelGo.transform, font, $"SortItem_{_modes[i]}", _modeLabels[i],
                    new Vector2(Margin + i * (ItemWidth + Spacing), Margin), ItemWidth, ItemHeight,
                    () => OnSortItemClicked(modeCopy));
            }

            // 展开按钮(最左):打开侧边选歌器。UseSelectorWindow=false 时整个隐藏
            if (SettingManager.UseSelectorWindow)
            {
                CreateMenuButton(panelGo.transform, font, "SortItem_Expand", "展开",
                    new Vector2(Margin + _modes.Length * (ItemWidth + Spacing), Margin), ItemWidth, ItemHeight,
                    OnExpandClicked);
            }

            rt.sizeDelta = new Vector2(ItemWidth * itemCount + Spacing * (itemCount - 1) + Margin, ItemHeight + Margin);
            _panelRt = rt;

            _canvasGo.SetActive(false); // 等进入选歌列表界面再显示
            _initialized = true;
            // v0.6.28:按钮是按默认色建的,高亮只在 RefreshHighlight 里刷——之前只有
            // 排序模式变更事件会触发它,打完歌回选曲时整个按钮条被 Cleanup→Initialize
            // 重建一遍,当前模式的高亮就丢了(重新点一下按钮才恢复)。重建完立即按
            // SettingManager 的当前状态恢复高亮,与 DifficultyBar.Initialize 末尾的
            // RefreshColors() 同一套路。
            RefreshHighlight();
            MelonLogger.Msg("[BetterSort] 底部排序按钮条已就绪(横向平铺:默认/完成度/md分数/md定数/moe分数/moe定数/展开)");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] SortPopupMenu 初始化失败:{ex.Message}\n{ex.StackTrace}");
            Cleanup();
        }
    }

    private static void CreateMenuButton(
        Transform parent, Font font, string name, string label, Vector2 pos, float w, float h, System.Action onClick)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, worldPositionStays: false);
        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot = new Vector2(0, 0);
        rt.anchoredPosition = pos;
        rt.sizeDelta = new Vector2(w, h);

        var img = go.AddComponent<Image>();
        img.color = Color.white;
        img.raycastTarget = true;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = img;
        btn.onClick.AddListener(onClick);
        btn.colors = new ColorBlock
        {
            normalColor      = BgNormal,
            highlightedColor = BgHover,
            pressedColor     = new Color(0.10f, 0.15f, 0.25f, 1f),
            selectedColor    = BgNormal,
            disabledColor    = new Color(0.4f, 0.4f, 0.4f, 0.5f),
            colorMultiplier  = 1f,
            fadeDuration     = 0.06f,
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
        t.fontSize = 17;
        t.fontStyle = FontStyle.Bold;
        t.color = new Color(0.9f, 0.9f, 0.9f, 1f);
        t.alignment = TextAnchor.MiddleCenter;
        t.text = label;
        t.raycastTarget = false;
    }

    /// <summary>每帧驱动:按面板状态显隐(常驻,不再点击开合)。Main.OnUpdate 调用。</summary>
    public static void Tick()
    {
        if (!_initialized || _canvasGo == null) return;
        try
        {
            // 侧边栏开着时排序条保留(v0.6.9 按反馈,不再消失)
            var visible = StageVisibility.IsSongListVisible;
            if (_canvasGo.activeSelf != visible) _canvasGo.SetActive(visible);
        }
        catch { /* 容错 */ }
    }

    private static void OnSortItemClicked(SortMode mode)
    {
        // 关键:先清 EventSystem 选中态——否则玩家按回车进歌时,UGUI Submit 会把
        // 回车路由给这个按钮再点一次(实测:达成率↓点过后按回车,排序翻转成 ↑ 且进错歌)
        UiSelect.Deselect();
        if (SettingManager.SortMode == mode)
        {
            // 同一模式再点 = 翻转升降序。SetAscending 触发事件,
            // Main.ReapplyGameListSort 对当前列表原地重排(不重建,筛选不变)
            SettingManager.SetAscending(!SettingManager.SortAscending);
            return;
        }
        // v0.6.33:新模式用各自默认方向(首字母 A→Z 升序,其余降序),与侧边栏入口
        // 和 SortMode 文档一致——旧版写死 false,右下角选"首字母"恒为 Z→A。
        SettingManager.SetSortModeAndAscending(mode, SortEngine.DefaultAscendingFor(mode));
        // 批量设置只按实际变更触发一轮事件:旧版分开 SetSortMode+SetAscending 会同帧
        // 连发两个事件——侧边栏开着时第一个事件以旧方向重建、第二个被同帧去重吞掉
        // (显示与设置不一致);关着时游戏列表被全量重排两遍。
        // (不重建列表,玩家筛选保持不变)
    }

    private static void OnExpandClicked()
    {
        UiSelect.Deselect(); // 同上:防止回车重复触发"展开"
        if (!SettingManager.UseSelectorWindow)
        {
            MelonLogger.Msg("[BetterSort] UseSelectorWindow=false,展开不可用(用排序模式原地重排)");
            return;
        }
        try
        {
            if (!SelectorWindow.IsReady()) SelectorWindow.Initialize();
            if (SelectorWindow.IsReady()) SelectorWindow.Open();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 展开侧边栏失败:{ex.Message}");
        }
    }

    /// <summary>排序模式变化后刷新高亮(Main 订阅的事件里调用)。</summary>
    public static void OnSortModeChanged()
    {
        if (_initialized) RefreshHighlight();
    }

    private static void RefreshHighlight()
    {
        if (_panelRt == null) return;
        var current = SettingManager.SortMode;
        var ascending = SettingManager.SortAscending;
        // 子节点 0..5 = 六个排序模式,6(若有) = 展开按钮;_modes[i] 与子节点同序
        var childCount = _panelRt.childCount;
        for (var i = 0; i < childCount; i++)
        {
            var child = _panelRt.GetChild(i);
            var btn = child.GetComponent<Button>();
            if (btn == null) continue;
            bool isSel = i < _modes.Length && _modes[i] == current;
            var normal = isSel ? BgSelected : BgNormal;
            var block = btn.colors;
            block.normalColor = normal;
            block.selectedColor = normal;
            block.highlightedColor = isSel ? new Color(1.0f, 0.65f, 0.30f, 1f) : BgHover;
            btn.colors = block;

            // 选中按钮文字带方向箭头(再点同一按钮 = 翻转)。
            // 注意 _modes 只有 6 个元素,展开按钮(子节点 6)不能进这个分支
            if (i >= _modes.Length) continue;
            var labelGo = child.GetChild(0);
            var t = labelGo.GetComponent<Text>();
            if (t != null)
            {
                t.text = isSel
                    ? SortEngine.DisplayName(_modes[i]) + (SettingManager.SortMode == SortMode.Default ? "" : (ascending ? " ↑" : " ↓"))
                    : SortEngine.DisplayName(_modes[i]);
            }
        }
    }

    public static void Cleanup()
    {
        if (_canvasGo != null) UnityEngine.Object.Destroy(_canvasGo);
        _canvasGo = null;
        _panelRt = null;
        _initialized = false;
    }
}
