using BetterSort.Sort;
using MuseDashMirror.UI;
using UnityEngine;
using UnityEngine.UI;

namespace BetterSort.UI;

/// <summary>
/// 左下角难度档位按钮条(v0.6.4 加回,v0.6.5 增加隐藏档),风格与右下排序条统一:
/// 萌新/高手/大触/隐藏/弹幕 + 隐藏(最右)。
/// <para>
/// **只影响信息窗,不影响排序和游戏列表。** 选中某档 = 信息窗显示该难度数据
/// (无谱面显示空);选"隐藏" = 信息窗整个隐藏,侧边栏 hover 也不弹。
/// 默认大触。"隐藏"参与轮换:点信息窗 = 大触→隐藏→弹幕→萌新→高手→隐藏窗口→大触…
/// </para>
/// </summary>
internal static class DifficultyBar
{
    private static readonly DifficultyBucket[] _buckets =
    {
        DifficultyBucket.Easy,
        DifficultyBucket.Hard,
        DifficultyBucket.Master,
        DifficultyBucket.Hidden,
        DifficultyBucket.Danmaku,
    };

    private static readonly string[] _labels = { "萌新", "高手", "大触", "隐藏", "弹幕" };

    private static GameObject? _canvasGo;
    private static RectTransform? _barRt;
    private static bool _initialized;

    /// <summary>信息窗当前显示的难度档;null = 隐藏信息窗。默认大触。SongInfoPanel 读取。</summary>
    public static DifficultyBucket? SelectedBucket { get; private set; } = DifficultyBucket.Master;

    /// <summary>信息窗是否处于隐藏态(隐藏时侧边栏 hover 也不弹)。</summary>
    public static bool IsHidden => SelectedBucket == null;

    private const float ItemWidth = 76f;
    private const float ItemHeight = 46f;
    private const float Spacing = 6f;
    private const float Margin = 16f;
    private const int ItemCount = 5; // 5 档(隐藏窗按钮已去掉,轮换仍可达隐藏态)

    private static readonly Color BgNormal   = new(0.16f, 0.18f, 0.26f, 0.92f);
    private static readonly Color BgHover    = new(0.30f, 0.36f, 0.50f, 0.95f);
    private static readonly Color BgSelected = new(0.95f, 0.55f, 0.20f, 1f);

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

            _canvasGo = CanvasUtils.CreateOverlayCanvas("BetterSortDiffBarCanvas");
            if (_canvasGo == null) { MelonLogger.Warning("[BetterSort] DifficultyBar: 创建 canvas 失败"); return; }
            var canvas = _canvasGo.GetComponent<Canvas>();
            if (canvas != null) canvas.sortingOrder = 33500;

            var barGo = new GameObject("DiffBarPanel");
            barGo.transform.SetParent(_canvasGo.transform, worldPositionStays: false);
            var rt = barGo.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0, 0);
            rt.anchorMax = new Vector2(0, 0);
            rt.pivot = new Vector2(0, 0);
            rt.anchoredPosition = new Vector2(Margin, Margin);
            rt.sizeDelta = new Vector2(ItemWidth * ItemCount + Spacing * (ItemCount - 1) + Margin, ItemHeight + Margin);
            _barRt = rt;

            var bg = barGo.AddComponent<Image>();
            bg.color = new Color(0.05f, 0.06f, 0.10f, 0.92f);
            bg.raycastTarget = true;

            var font = SortIndicator.GetCjkFontOrDefault();
            for (var i = 0; i < ItemCount; i++)
            {
                var bucket = _buckets[i];
                var go = new GameObject($"DiffItem_{_buckets[i]}");
                go.transform.SetParent(barGo.transform, worldPositionStays: false);
                var crt = go.AddComponent<RectTransform>();
                crt.anchorMin = new Vector2(0, 0);
                crt.anchorMax = new Vector2(0, 0);
                crt.pivot = new Vector2(0, 0);
                crt.anchoredPosition = new Vector2(Margin + i * (ItemWidth + Spacing), Margin);
                crt.sizeDelta = new Vector2(ItemWidth, ItemHeight);

                var img = go.AddComponent<Image>();
                img.color = Color.white;
                img.raycastTarget = true;

                var btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                var bucketCopy = bucket;
                System.Action wrapper = () => OnItemClicked(bucketCopy);
                btn.onClick.AddListener(wrapper);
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
                t.fontSize = 16;
                t.fontStyle = FontStyle.Bold;
                t.color = new Color(0.9f, 0.9f, 0.9f, 1f);
                t.alignment = TextAnchor.MiddleCenter;
                t.text = _labels[i];
                t.raycastTarget = false;
            }

            RefreshColors();
            _canvasGo.SetActive(false);
            _initialized = true;
            MelonLogger.Msg("[BetterSort] 左下角难度档位条已就绪(萌新/高手/大触/隐藏/弹幕/隐藏窗,默认大触,仅影响信息窗)");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] DifficultyBar 初始化失败:{ex.Message}\n{ex.StackTrace}");
            Cleanup();
        }
    }

    /// <summary>每帧驱动显隐。Main.OnUpdate 调用。</summary>
    public static void Tick()
    {
        if (!_initialized || _canvasGo == null) return;
        try
        {
            var visible = StageVisibility.IsSongListVisible;
            if (_canvasGo.activeSelf != visible) _canvasGo.SetActive(visible);
        }
        catch { /* 容错 */ }
    }

    /// <summary>轮换到下一个状态(信息窗点击时调用):5 档之后是"隐藏窗",再点回到萌新。</summary>
    public static void Cycle()
    {
        // 当前是隐藏窗 → 回到萌新;否则下一档;弹幕之后 → 隐藏窗
        if (SelectedBucket == null)
        {
            SetSelected(_buckets[0]);
            return;
        }
        var idx = Array.IndexOf(_buckets, SelectedBucket.Value);
        SetSelected(idx + 1 < _buckets.Length ? _buckets[idx + 1] : null);
    }

    private static void OnItemClicked(DifficultyBucket? bucket)
    {
        UiSelect.Deselect(); // 防回车二次触发(见 UiSelect 注释)
        SetSelected(bucket);
    }

    private static void SetSelected(DifficultyBucket? bucket)
    {
        if (SelectedBucket == bucket) return;
        SelectedBucket = bucket;
        MelonLogger.Msg($"[BetterSort] 信息窗难度档:{bucket?.ToString() ?? "隐藏窗"}");
        RefreshColors();
        // 信息窗立即按新档重显示(它自己的 Tick 会在下一帧处理)
        SongInfoPanel.Invalidate();
    }

    private static void RefreshColors()
    {
        if (_barRt == null) return;
        for (var i = 0; i < ItemCount && i < _barRt.childCount; i++)
        {
            var child = _barRt.GetChild(i);
            var btn = child.GetComponent<Button>();
            if (btn == null) continue;
            bool isSel = !IsHidden && _buckets[i] == SelectedBucket;
            var normal = isSel ? BgSelected : BgNormal;
            var block = btn.colors;
            block.normalColor = normal;
            block.selectedColor = normal;
            block.highlightedColor = isSel ? new Color(1.0f, 0.65f, 0.30f, 1f) : BgHover;
            btn.colors = block;
        }
    }

    public static void Cleanup()
    {
        if (_canvasGo != null) UnityEngine.Object.Destroy(_canvasGo);
        _canvasGo = null;
        _barRt = null;
        _initialized = false;
    }
}
