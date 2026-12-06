using BetterSort.Data;
using BetterSort.Sort;
using MuseDashMirror.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BetterSort.UI;

/// <summary>
/// 选歌器窗口的单行视图。13 列布局(v0.6 加编号 + md分数/moe分数):
///   [编号  曲名  档位  难度  md  moe  md分  moe分  达成率  分数  排名  FC/AP  BPM]
/// 所有单元格都使用 MuseDashMirror 的 CJK 字体(SourceHanSansCN-Heavy),保证中文不乱码。
/// 整行是一个 Button,点击时通过 <see cref="HandleAnyRowClick"/> 分发到对应回调。
/// </summary>
internal static class SongRowView
{
    // 列宽(像素),总宽 = sum。改这一处要同步改 SelectorWindow 的 ScrollRect 宽度。
    internal const float IndexWidth = 46f;     // 编号(1 开始,当前排序下的位次)
    internal const float NameWidth = 190f;
    internal const float BucketWidth = 60f;   // 档位:萌新/高手/大触/隐藏/弹幕
    internal const float LevelWidth = 50f;    // 难度(官方等级数字)
    internal const float MdWidth = 58f;
    internal const float MoeWidth = 62f;
    internal const float MdScoreWidth = 62f;  // md分数(实际获得定数)
    internal const float MoeScoreWidth = 62f; // moe分数(实际获得定数)
    internal const float AchievementWidth = 86f;
    internal const float ScoreWidth = 90f;
    internal const float RankWidth = 80f;      // 排名
    internal const float ComboWidth = 66f;     // FC/AP
    internal const float BpmWidth = 56f;
    internal const float RowHeight = 28f;

    // 奇偶底色 + hover 色,直接交给 Button.colors.normalColor / highlightedColor。
    // 不用 bg.color 预设(Selectable.CrossFadeColor 会覆盖 Image.color)。
    private static readonly Color RowOdd = new(0.10f, 0.12f, 0.18f, 0.85f);
    private static readonly Color RowEven = new(0.16f, 0.18f, 0.24f, 0.85f);
    private static readonly Color RowHover = new(0.28f, 0.45f, 0.75f, 0.95f);
    private static readonly Color RowPressed = new(0.45f, 0.60f, 0.85f, 1f);
    private static readonly Color TextDefault = new(1f, 1f, 1f, 1f);
    private static readonly Color TextDim = new(0.55f, 0.55f, 0.55f, 1f);
    private static readonly Color TextAccent = new(1f, 0.92f, 0.6f, 1f);
    private static readonly Color FcColor = new(0.40f, 0.85f, 1f, 1f);
    private static readonly Color ApColor = new(1f, 0.85f, 0.30f, 1f);

    // 行名格式:"BetterSortRow_{index}"——HandleAnyRowClick 解析 index
    internal const string RowNamePrefix = "BetterSortRow_";

    // 每行的回调表(index → 回调)。RebuildList 时注册,ClearRowChildren 时清空。
    private static readonly System.Collections.Generic.Dictionary<int, System.Action<int>> _rowHandlers
        = new System.Collections.Generic.Dictionary<int, System.Action<int>>();

    /// <summary>
    /// 在 <paramref name="parent"/> 下创建一行,绑定 <paramref name="song"/> 数据。
    /// 点击整行触发 <paramref name="onClick"/>(由 <see cref="HandleAnyRowClick"/> 路由)。
    /// <paramref name="cells"/> 返回该行 13 个单元格的 Text(按列序),供 <see cref="Bind"/> 复用。
    /// </summary>
    public static GameObject Create(Transform parent, SongInfo song, int index, bool odd, System.Action<int> onClick, out Text[] cells)
    {
        // 用 GameObject 名字编码 index,避开 IL2CPP 不支持自定义 MonoBehaviour subclass
        // + 泛型 lambda + AddComponent<T> 三大组合的坑。
        var go = new GameObject($"{RowNamePrefix}{index}");
        go.transform.SetParent(parent, worldPositionStays: false);

        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1); // 左上角对齐(配合 Content 的 (0,1) pivot)
        rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(TotalWidth(), RowHeight);
        // 立即摆到位(审计 MEDIUM 修复):分帧绑定期间新行在被 Bind 前会停留在
        // (0,0) 叠在第一行上,首帧视口顶部显示错位行。Create 时按 index 摆好,
        // 之后的 Bind 只更新内容(位置微调仍由 BindNextChunk 兜底)。
        rt.anchoredPosition = new Vector2(0, -(index + 1) * (RowHeight + 4f));

        // bg 同时是 Button.targetGraphic——Selectable.CrossFadeColor 会
        // 直接覆盖 Image.color,所以"奇偶行底色"必须通过 colors.normalColor
        // 提供,而不是预先设 bg.color。每行的 colors 实例独立,可以差异化。
        var bg = go.AddComponent<Image>();
        bg.color = Color.white; // 占位,马上被 Button.colors.normalColor 覆盖
        bg.raycastTarget = true;

        var btn = go.AddComponent<Button>();
        btn.targetGraphic = bg;

        // 用 Button.colors 切换行底色:normal = 奇/偶底色,highlighted = hover 色,
        // pressed = 按下色。每行用独立的 ColorBlock 实例,保留奇偶差异。
        var normalCol = odd ? RowOdd : RowEven;
        var block = new ColorBlock
        {
            normalColor = normalCol,
            highlightedColor = RowHover,
            pressedColor = RowPressed,
            selectedColor = normalCol,
            disabledColor = new Color(0.4f, 0.4f, 0.4f, 0.5f),
            colorMultiplier = 1f,
            fadeDuration = 0.06f,
        };
        btn.colors = block;

        // 所有行共用一个静态点击处理(规避 lambda + capture + UnityAction 转换坑)。
        // 通过 EventSystem.currentSelectedGameObject 知道是哪个 row 被点了。
        // Button.onClick.AddListener 接受 Action(无参)隐式转换为 UnityAction。
        _rowHandlers[index] = onClick;
        System.Action wrapper = HandleAnyRowClick;
        btn.onClick.AddListener(wrapper);

        var font = SortIndicator.GetCjkFontOrDefault();
        float x = 0f;

        // 列序(v0.6):编号 曲名 档位 难度 md md分 moe moe分 达成率 分数 排名 FC/AP BPM
        // (md/moe 各与自己的分数列相邻,与列头 "md >> md分" 配对一致,v0.6.36 交错重排)
        x = AddCell(go.transform, font, (index + 1).ToString(), x, IndexWidth, TextDim, align: TextAnchor.MiddleCenter);
        // 曲名用 BestFit 缩字号适配列宽:旧版 Overflow 会直接把长曲名画到档位列上(遮挡)
        x = AddCell(go.transform, font, song.Name, x, NameWidth, TextDefault, truncate: true, bestFit: true);
        x = AddCell(go.transform, font, FormatBucket(song.Bucket), x, BucketWidth, TextAccent, align: TextAnchor.MiddleCenter);
        x = AddCell(go.transform, font, FormatLevel(song.Level), x, LevelWidth, TextAccent, align: TextAnchor.MiddleCenter);
        x = AddCell(go.transform, font, FormatMd(song.MdRating), x, MdWidth,
            song.MdRating > 0 ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        // 实际获得定数:定数×表现系数;未打或无定数显示 "—"
        x = AddCell(go.transform, font, FormatScore_(song.MdScore, "0.00"), x, MdScoreWidth,
            song.MdScore > 0 ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        x = AddCell(go.transform, font, FormatMoe(song.MoeRating), x, MoeWidth,
            song.MoeRating > 0 ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        x = AddCell(go.transform, font, FormatScore_(song.MoeScore, "0.00"), x, MoeScoreWidth,
            song.MoeScore > 0 ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        // 达成率:BestAccuracy 已经是百分比 (0-100),直接显示
        x = AddCell(go.transform, font, FormatAchievement(song.BestAccuracy), x, AchievementWidth,
            song.HasAccuracy ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        x = AddCell(go.transform, font, FormatScore(song.BestScore), x, ScoreWidth,
            song.HasScore ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        x = AddCell(go.transform, font, FormatRank(song.LeaderboardRank), x, RankWidth,
            song.LeaderboardRank.HasValue ? TextAccent : TextDim, align: TextAnchor.MiddleRight);
        x = AddComboCell(go.transform, font, song, x, ComboWidth);
        AddCell(go.transform, font, FormatBpm(song.Bpm), x, BpmWidth,
            song.Bpm > 0 ? TextDefault : TextDim, align: TextAnchor.MiddleRight);
        // 行根宽度 = 13 列之和(TotalWidth 不再含分隔补宽),与列头/面板宽对齐:
        // 不再有"面板右缘外的可点死区"(点它会同时触发关窗和跳歌)。

        // 子物体创建顺序 = 列序,直接按顺序收集(bg 上的 Button 没有 Text,不会混入)
        cells = go.GetComponentsInChildren<Text>(false);
        return go;
    }

    /// <summary>
    /// 复用已创建的行:只更新行名/回调/底色/13 个单元格文本与颜色,
    /// 不销毁重建(v0.6.6 卡顿优化:切排序时 314 行全量重建一帧 4000+ 对象是卡顿根源)。
    /// </summary>
    public static void Bind(GameObject row, Text[] cells, SongInfo song, int index, bool odd, System.Action<int> onClick)
    {
        row.name = $"{RowNamePrefix}{index}";
        _rowHandlers[index] = onClick;

        var btn = row.GetComponent<Button>();
        if (btn != null)
        {
            var normalCol = odd ? RowOdd : RowEven;
            var block = btn.colors;
            block.normalColor = normalCol;
            block.selectedColor = normalCol; // EventSystem 残留选中态防串色
            btn.colors = block;
        }

        if (cells == null || cells.Length < 13) return;
        Set(cells[0], (index + 1).ToString(), TextDim);
        Set(cells[1], song.Name, TextDefault);
        Set(cells[2], FormatBucket(song.Bucket), TextAccent);
        Set(cells[3], FormatLevel(song.Level), TextAccent);
        Set(cells[4], FormatMd(song.MdRating), song.MdRating > 0 ? TextDefault : TextDim);
        Set(cells[5], FormatScore_(song.MdScore, "0.00"), song.MdScore > 0 ? TextDefault : TextDim);
        Set(cells[6], FormatMoe(song.MoeRating), song.MoeRating > 0 ? TextDefault : TextDim);
        Set(cells[7], FormatScore_(song.MoeScore, "0.00"), song.MoeScore > 0 ? TextDefault : TextDim);
        Set(cells[8], FormatAchievement(song.BestAccuracy), song.HasAccuracy ? TextDefault : TextDim);
        Set(cells[9], FormatScore(song.BestScore), song.HasScore ? TextDefault : TextDim);
        Set(cells[10], FormatRank(song.LeaderboardRank), song.LeaderboardRank.HasValue ? TextAccent : TextDim);

        // FC/AP 单元格:文字 + 颜色 + 粗体一起切
        if (cells[11] != null)
        {
            if (song.IsAllPerfect) { cells[11].text = "AP"; cells[11].color = ApColor; }
            else if (song.IsFullCombo) { cells[11].text = "FC"; cells[11].color = FcColor; }
            else { cells[11].text = "—"; cells[11].color = TextDim; }
            cells[11].fontStyle = (cells[11].text == "—") ? FontStyle.Normal : FontStyle.Bold;
        }

        Set(cells[12], FormatBpm(song.Bpm), song.Bpm > 0 ? TextDefault : TextDim);
    }

    private static void Set(Text t, string s, Color c)
    {
        // 跳过未变化的写入:SetString 会让该 Text 网格重建,池化复用时大部分格
        // 常常没变(尤其翻升降序),省掉的就是重排时的主要 CPU
        if (t.text != s) t.text = s;
        if (t.color != c) t.color = c;
    }

    /// <summary>
    /// 所有 row 共享的点击处理。UnityEvent.AddListener 接受无参 Action,
    /// 这里用静态方法 + 通过 EventSystem.currentSelectedGameObject 反查 index。
    /// </summary>
    private static void HandleAnyRowClick()
    {
        try
        {
            // 鼠标点击 Button 时,EventSystem 会把 currentSelectedGameObject 设为该 Button
            // (Keyboard navigation 也会更新)。这是获取"哪个 row 被点了"的最稳办法。
            var es = EventSystem.current;
            if (es == null) return;
            var selected = es.currentSelectedGameObject;
            if (selected == null) return;
            var name = selected.name;
            if (string.IsNullOrEmpty(name) || !name.StartsWith(RowNamePrefix)) return;
            var idxStr = name.Substring(RowNamePrefix.Length);
            if (!int.TryParse(idxStr, out var index)) return;
            if (_rowHandlers.TryGetValue(index, out var handler))
            {
                handler(index);
                // M13 修复:路由到 handler 后立刻清 EventSystem 选中态。
                // 之前各 handler 自己的 UiSelect.Deselect() 只对鼠标点击路径有效;
                // 回车 / 键盘导航触发的 UGUI Submit 走的是 EventSystem.selectedGameObject,
                // 不会经过 handler 之前的 lambda。点 row → selected=row → 回车 →
                // 再次触发 row 的 onClick → 重复跳同一首。这里收口处理。
                UiSelect.Deselect();
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] HandleAnyRowClick 失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 清空所有行回调(SelectorWindow 重建列表时调用,避免旧的 index 泄漏)。
    /// </summary>
    public static void ClearAllHandlers()
    {
        _rowHandlers.Clear();
    }

    /// <summary>裁掉 index >= count 的旧回调(列表缩小时防驻留;池化行的覆盖写已保证正确性)。</summary>
    public static void TrimHandlers(int count)
    {
        // M2 修复:直接 foreach _rowHandlers.Keys 时,同帧 BindNextChunk 末尾可能
        // 还在写 _rowHandlers[index] = onClick(切档时 _rowPool 缩到 < count 但
        // Create 阶段仍向 _rowHandlers 写),触发 Collection was modified。
        // 先快照 keys 再枚举。
        var snapshot = new List<int>(_rowHandlers.Keys);
        List<int>? toRemove = null;
        foreach (var key in snapshot)
        {
            if (key >= count)
            {
                toRemove ??= new List<int>();
                toRemove.Add(key);
            }
        }
        if (toRemove != null)
        {
            foreach (var k in toRemove) _rowHandlers.Remove(k);
        }
    }

    // 列头 ">>" 装饰(md 与 md分 之间、moe 与 moe分 之间,呼应信息窗
    // "md定数 >> md分数" 的行格式)**不参与任何布局**:旧版把 36px 分隔计入
    // TotalWidth/行根宽度、并把分隔推进列头 x 累计,导致列头从"md分"列起比
    // 行数据右偏 18/36px、行根超出面板 990 的 14px 仍是可点 raycast 区
    // (点那里会"关窗 + 跳歌"同时触发)、列头总宽超面板被裁掉右缘
    // (v0.6.28 审计修复)。现在行/列头/内容宽统一 = 13 列之和。

    // 行/内容实际宽度 = 13 列之和(分隔装饰不占布局)。
    // 改列宽要同步改 SelectorWindow 的 PanelWidth(须 ≥ 此值 + 边距)。
    public static float TotalWidth() =>
        IndexWidth + NameWidth + BucketWidth + LevelWidth + MdWidth + MdScoreWidth +
        MoeWidth + MoeScoreWidth + AchievementWidth + ScoreWidth + RankWidth +
        ComboWidth + BpmWidth;

    /// <summary>
    /// 绑定期点击门禁:开/关行背景 Image 的 raycast。未绑定的行显示的还是旧排序数据,
    /// 可点会跳到新排序同槽位的另一首歌;关 raycast 让点击落空且无视觉变化
    /// (Button.interactable=false 会把整行染成 disabled 灰色)。
    /// </summary>
    public static void SetRowClickable(GameObject row, bool clickable)
    {
        var img = row != null ? row.GetComponent<Image>() : null;
        if (img != null) img.raycastTarget = clickable;
    }

    private static float AddCell(
        Transform parent, Font font, string text, float x, float width,
        Color color, TextAnchor align = TextAnchor.MiddleLeft, bool truncate = false, bool bestFit = false)
    {
        var go = new GameObject("Cell");
        go.transform.SetParent(parent, worldPositionStays: false);

        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot = new Vector2(0, 0);
        rt.anchoredPosition = new Vector2(x + 6f, 0); // 6px 内边距
        rt.sizeDelta = new Vector2(width - 12f, RowHeight);

        var t = go.AddComponent<Text>();
        t.font = font;
        t.fontSize = 16;
        t.color = color;
        t.alignment = align;
        // BestFit 需要 Wrap 才会按矩形宽度约束选字号(Overflow 会绕过宽度约束,
        // 退化为永远最小字号);行高只有 28px 装不下第二行,最终效果 = 单行缩字
        t.horizontalOverflow = (truncate && !bestFit) ? HorizontalWrapMode.Overflow : HorizontalWrapMode.Wrap;
        t.verticalOverflow = VerticalWrapMode.Truncate;
        if (bestFit)
        {
            // Unity Text Best Fit:在 [min,max] 里选能塞进矩形的最大字号,
            // 长曲名自动缩小而不是溢出遮挡相邻列
            t.resizeTextForBestFit = true;
            t.resizeTextMinSize = 9;
            t.resizeTextMaxSize = 16;
        }
        t.raycastTarget = false;
        t.supportRichText = false;
        t.text = text;
        return x + width;
    }

    private static float AddComboCell(Transform parent, Font font, SongInfo song, float x, float width)
    {
        var go = new GameObject("ComboCell");
        go.transform.SetParent(parent, worldPositionStays: false);

        var rt = go.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 0);
        rt.anchorMax = new Vector2(0, 0);
        rt.pivot = new Vector2(0, 0);
        rt.anchoredPosition = new Vector2(x + 6f, 0);
        rt.sizeDelta = new Vector2(width - 12f, RowHeight);

        string label;
        Color color;
        if (song.IsAllPerfect) { label = "AP"; color = ApColor; }
        else if (song.IsFullCombo) { label = "FC"; color = FcColor; }
        else { label = "—"; color = TextDim; }

        var t = go.AddComponent<Text>();
        t.font = font;
        t.fontSize = 16;
        t.color = color;
        t.alignment = TextAnchor.MiddleCenter;
        t.fontStyle = (label == "—") ? FontStyle.Normal : FontStyle.Bold;
        t.text = label;
        t.raycastTarget = false;
        return x + width;
    }

    internal static string FormatBucket(BetterSort.Sort.DifficultyBucket bucket) => bucket switch
    {
        BetterSort.Sort.DifficultyBucket.Easy => "萌新",
        BetterSort.Sort.DifficultyBucket.Hard => "高手",
        BetterSort.Sort.DifficultyBucket.Master => "大触",
        BetterSort.Sort.DifficultyBucket.Hidden => "隐藏",
        BetterSort.Sort.DifficultyBucket.Danmaku => "弹幕",
        _ => "—",
    };

    internal static string FormatLevel(int level) =>
        level <= 0 ? "—" : level.ToString();

    // result_acc 来自游戏日志已经是百分比(0–100),不再 *100
    internal static string FormatAchievement(float? acc) =>
        acc.HasValue ? $"{acc.Value:0.00}%" : "—";

    internal static string FormatScore(int? score) =>
        score.HasValue ? score.Value.ToString("N0") : "—";

    internal static string FormatRank(int? rank) =>
        rank.HasValue ? $"#{rank.Value:N0}" : "—";

    internal static string FormatBpm(int bpm) =>
        bpm > 0 ? bpm.ToString() : "—";

    internal static string FormatMd(float md) =>
        md > 0 ? md.ToString("0.0") : "—";

    internal static string FormatMoe(float moe) =>
        moe > 0 ? moe.ToString("0.00") : "—";

    /// <summary>实际获得定数(2 位小数);0 显示 "—"。</summary>
    internal static string FormatScore_(float v, string fmt) =>
        v > 0 ? v.ToString(fmt) : "—";
}