using System.Globalization;

namespace BetterSort.Sort.Comparers;

/// <summary>
/// 把字符串按"字母序"归一化到一个可比较的字符串:
/// - ASCII 字母/数字:转大写,原样
/// - CJK 表意文字:查拼音首字母(内嵌 URO 全量平表 + 手工覆盖表)
/// - 假名:五十音行 → 罗马字首字母(か行→K、ざ行→Z ...)
/// - 谚文音节:初声 → 拉丁字母(ㅇ 零声母无字母,落 Z 码点尾桶)
/// - 全角英数字(Ａ-Ｚ/０-９):先归一成半角再分桶
/// 返回值桶序(Ordinal 比较):单字母桶 A–Z(ASCII/拼音/假名/谚文混排) &lt;
/// "Y…" 兜底块(其他字母/符号) &lt; "Z…" 码点块(查不到拼音的表意文字)。
/// </summary>
internal static class FirstLetterKey
{
    // Normalize 结果缓存(键=曲名原文):List.Sort 每次重排对同一曲名反复调用
    // Normalize O(n log n) 次,每次都做剥括号/查拼音表,全量重建时纯浪费。
    // 曲名集合一个会话内有界(全曲库 ~743 首),命中即返回。
    // 仅主线程访问(比较器只经 SortEngine.ApplySort 在主线程跑),无需加锁。
    private static readonly Dictionary<string, string> _normalizeCache = new(StringComparer.Ordinal);

    public static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (_normalizeCache.TryGetValue(s, out var cached)) return cached;
        var normalized = NormalizeCore(s);
        _normalizeCache[s] = normalized;
        return normalized;
    }

    private static string NormalizeCore(string s)
    {
        // 跳过前导空白和括号里的发行商信息("doppelganger (Game Ver.)" 这种)
        s = s.Trim();
        // 剥掉前导括号组(审计 L6 修复:注释承诺剥括号但旧代码只 Trim,
        // "(Game Ver.) doppelganger" 会落进 Y( 桶)
        while (!string.IsNullOrEmpty(s) && (s[0] == '(' || s[0] == '（' || s[0] == '[' || s[0] == '【'))
        {
            // 闭括号必须含半角 ']':开括号集合收了 '[',若闭集合只有全角 '］',
            // "[Bonus] Song" 这类曲名剥括号失败落进 Y 兜底桶(v0.6.28 审计修复)
            var close = s.IndexOfAny(new[] { ')', ']', '］', '）', '】' }, 1);
            if (close < 0) break; // 没有配对括号:不剥
            s = s[(close + 1)..].Trim();
        }
        // 跳过前导连音符/间隔号(ー・·―等):它们不是字母,不跳过会把
        // "ー"开头的日文曲名挤进 Y 兜底桶,失去行归组
        while (!string.IsNullOrEmpty(s) && IsLeadingConnector(s[0]))
        {
            s = s[1..].TrimStart();
        }
        // Trim 后可能为空（纯空白 / 不可见字符）—— 返回 fallback 而不是 s[0] 抛
        if (string.IsNullOrEmpty(s)) return "Z0";

        var first = s[0];
        // 全角英数归一(U+FF01–FF5E 减 0xFEE0):"Ａbcd" 归 A 桶而不是 Y 兜底
        // (注意 ToUpperInvariant 不做宽度折叠,'ａ' 大写后仍是全角 Ａ)
        if (first >= '\uFF01' && first <= '\uFF5E') first = (char)(first - 0xFEE0);

        // 简单 ASCII 路径:第一个字符是字母/数字就直接用
        if (IsAsciiLetterOrDigit(first))
        {
            return char.ToUpperInvariant(first).ToString();
        }

        // 假名(含半角片假名):五十音行 → 罗马字首字母
        var kana = TryGetKanaInitial(first);
        if (kana.HasValue) return kana.Value.ToString();

        // 谚文音节:初声 → 拉丁字母
        var hangul = TryGetHangulInitial(first);
        if (hangul is not null) return hangul;

        // CJK 表意文字:尝试取拼音首字母
        if (IsCjkIdeograph(first))
        {
            var py = PinyinTable.Lookup(first);
            if (py.HasValue) return py.Value.ToString();
            // 降级:用字符的 Unicode 码点 + 一个字母前缀,确保 CJK 字符在 ASCII 之后
            return $"Z{(byte)((first >> 8) & 0xFF):X2}{(byte)(first & 0xFF):X2}";
        }

        // 其他 Unicode:降级到字符
        return $"Y{char.ToUpperInvariant(first)}";
    }

    private static bool IsAsciiLetterOrDigit(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    /// <summary>
    /// 识别 CJK 表意文字区段(仅含意文字;假名/谚文有各自归桶路径)。
    /// </summary>
    private static bool IsCjkIdeograph(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF)      // CJK Unified Ideographs
        || (c >= 0x3400 && c <= 0x4DBF)   // CJK Extension A
        || (c >= 0xF900 && c <= 0xFAFF);  // CJK Compatibility Ideographs

    /// <summary>前导连音符/间隔号:不是字母,分桶时跳到下一个有效字符。</summary>
    private static bool IsLeadingConnector(char c) =>
        c is '\u30FC'    // ー 长音符
            or '\u30FB'  // ・ 片假名中点
            or '\u00B7'  // · 中点
            or '\u2015'  // ― 水平线
            or '\u2013' or '\u2014'; // – — 连接号

    /// <summary>
    /// 假名 → 罗马字首字母。按五十音"行"归组(ち=chi、つ=tsu 在 Hepburn 拼法以
    /// C/T 开头,但归组跟随た行整体进 T;浊音行跟随清音行)。半角片假名先折算
    /// 等价字母再查。查不到(小书写/浊点符号等)返回 null。
    /// </summary>
    private static char? TryGetKanaInitial(char c)
    {
        // 半角片假名(ｦｧ..ﾝ)→ 等价全角片假名,复用同一条查表路径。
        // ｰ(FF70)/浊点 ﾞﾟ 不在表内,由 IsLeadingConnector/兜底处理。
        if (c >= '\uFF66' && c <= '\uFF9F')
        {
            var idx = c - '\uFF66';
            if (idx < HalfwidthKana.Length) c = HalfwidthKana[idx];
            else return null;
        }

        // 片假名 → 平假名(大部分等价映射是 -0x60;小ヶ等特例单列)
        if (c >= '\u30A1' && c <= '\u30F4') c = (char)(c - 0x60);
        else if (c == '\u30F5' || c == '\u30F6') return 'K'; // ヵ ヶ
        else if (c == '\u30F7' || c == '\u30F8' || c == '\u30F9') return 'V'; // ヷ ヸ ヹ
        else if (c == '\u30FA') return 'W'; // ヺ

        if (c < '\u3041' || c > '\u3094') return null;
        var i = c - '\u3041';
        var initial = KanaInitials[i];
        return initial != '?' ? initial : null;
    }


    /// <summary>
    /// 谚文音节(U+AC00–D7A3)按初声(choseong)归拉丁字母:
    /// ㄱ→G ㄲ→K ㄴ→N ㄷ→D ㄸ→T ㄹ→R ㅁ→M ㅂ→B ㅃ→P ㅅ→S ㅆ→S ㅈ→J ㅉ→J ㅊ→C ㅋ→K ㅌ→T ㅍ→P ㅎ→H。
    /// ㅇ 是零声母(无辅音),按 v0.6.33 语义落 Z 码点尾桶(返回 Z 前缀串)。
    /// </summary>
    private static string? TryGetHangulInitial(char c)
    {
        if (c < 0xAC00 || c > 0xD7A3) return null;
        var choseong = (c - 0xAC00) / 588;
        if (choseong == 11) // ㅇ:零声母
        {
            return $"Z{(byte)((c >> 8) & 0xFF):X2}{(byte)(c & 0xFF):X2}";
        }
        return ChoseongLetters[choseong].ToString();
    }

    // 平假名 ぁ(3041)..ゔ(3094) 逐码点对齐的罗马字首字母(共 84 位);
    // '?' = 无分配码点(0x308F)或未收录,返回 null 走兜底。
    // 顺序严格对齐码点,注意 っ(3063) 在 つ(3064) 之前;
    // た行整体 T(ち/つ Hepburn 为 chi/tsu,行归组按 T);浊音行跟随清音行。
    private const string KanaInitials =
        // ぁあぃいぅうぇえぉお
        "AAIIUUEEOO"
        // かがきぎくぐけげこご
        + "KGKGKGKGKG"
        // さざしじすずせぜそぞ
        + "SZSZSZSZSZ"
        // ただちぢっつ、てでとど
        + "TDTDTTTDTD"
        // なにぬねの
        + "NNNNN"
        // はばぱひびぴふぶぷへべぺほぼぽ
        + "HBPHBPHBPHBPHBP"
        // まみむめも
        + "MMMMM"
        // ゃやゅゆょよ
        + "YYYYYY"
        // らりるれろ
        + "RRRRR"
        // ゎわ(0x308F 无码点)ゐゑをんゔ
        + "WW?WWWNV";

    // 半角片假名 ｦ(FF66)..ﾝ(FF9D) 逐码点对齐 → 等价全角片假名(ｰ 映射为长音符 ー,
    // 其后走"未收录"兜底;ﾞﾟ 不在区间内)
    private const string HalfwidthKana =
        "ｦｧｨｩｪｫｬｭｮｯｰｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝ";

    // 谚文初声 19 个(0..18)逐位对齐;第 11 位(ㅇ,零声母)在 TryGetHangulInitial 单独处理,
    // 不经此表
    private const string ChoseongLetters = "GKNDTRMBPSS?JJCKTPH";

    /// <summary>
    /// 比较器友好的 Compare。两个空字符串相等;一个空、一个有内容时,空排前。
    /// 用 Ordinal(Normalize 已大写化,IgnoreCase 是冗余开销)。
    /// </summary>
    public static int Compare(string a, string b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        return string.Compare(na, nb, StringComparison.Ordinal);
    }
}

/// <summary>
/// 汉字 → 拼音首字母。两层结构:
/// <list type="bullet">
/// <item>_overrides:手工精修条目(多音字按曲名语境定死,如 长→C),优先生效;</item>
/// <item>_uroFlat:内嵌资源 pinyin_flat.txt,URO 区(4E00–9FFF)20992 个码点逐位
/// 存首字母(未知记 '.'),由 pinyin-pro 全量字典生成,覆盖 99.3%(20856/20992);
/// 查不到的字才降级到 Normalize 的 Z 码点尾桶。</item>
/// </list>
/// </summary>
internal static class PinyinTable
{
    // 注意声明顺序:静态字段初始化按声明顺序执行,被依赖字段必须声明在前,
    // 否则读到 null → TypeInitializationException → 首字母排序整条崩
    // (v0.4.5 实测复现;v0.6.33 重构曾把 _entries 挪到类尾,同款事故复发——
    // BuildOverrides 读到 null 的 _entries,点首字母排序即崩,日志实锤)。
    private static readonly char[] _uroFlat = LoadUroFlat();

    // 手工精修表数据:_overrides 的数据源,必须声明在 _overrides 之前(见上)。
    private static readonly (char Ch, char Initial)[] _entries = new (char Ch, char Initial)[]
    {
        ('不', 'B'), ('世', 'S'), ('东', 'D'), ('个', 'G'), ('为', 'W'),
        ('乌', 'W'), ('乐', 'Y'), ('九', 'J'), ('书', 'S'), ('乱', 'L'),
        ('云', 'Y'), ('亚', 'Y'), ('交', 'J'), ('人', 'R'), ('什', 'S'),
        ('从', 'C'), ('他', 'T'), ('以', 'Y'), ('们', 'M'), ('你', 'N'),
        ('信', 'X'), ('偶', 'O'), ('像', 'X'), ('儿', 'E'), ('先', 'X'),
        ('入', 'R'), ('全', 'Q'), ('八', 'B'), ('公', 'G'), ('六', 'L'),
        ('关', 'G'), ('内', 'N'), ('再', 'Z'), ('冬', 'D'), ('冲', 'C'),
        ('决', 'J'), ('几', 'J'), ('出', 'C'), ('分', 'F'), ('切', 'Q'),
        ('初', 'C'), ('别', 'B'), ('利', 'L'), ('到', 'D'), ('加', 'J'),
        ('动', 'D'), ('努', 'N'), ('勇', 'Y'), ('北', 'B'), ('十', 'S'),
        ('千', 'Q'), ('午', 'W'), ('去', 'Q'), ('反', 'F'), ('发', 'F'),
        ('变', 'B'), ('口', 'K'), ('古', 'G'), ('可', 'K'), ('吃', 'C'),
        ('同', 'T'), ('名', 'M'), ('后', 'H'), ('向', 'X'), ('吗', 'M'),
        ('吧', 'B'), ('听', 'T'), ('呀', 'Y'), ('呢', 'N'), ('周', 'Z'),
        ('味', 'W'), ('命', 'M'), ('和', 'H'), ('哀', 'A'), ('呐', 'N'),
        ('国', 'G'), ('圆', 'Y'), ('在', 'Z'), ('地', 'D'), ('场', 'C'),
        ('夜', 'Y'), ('大', 'D'), ('天', 'T'), ('奇', 'Q'), ('奈', 'N'),
        ('她', 'T'), ('好', 'H'), ('妖', 'Y'), ('妈', 'M'), ('子', 'Z'),
        ('字', 'Z'), ('存', 'C'), ('孤', 'G'), ('学', 'X'), ('宝', 'B'),
        ('实', 'S'), ('害', 'H'), ('家', 'J'), ('寂', 'J'), ('小', 'X'),
        ('少', 'S'), ('就', 'J'), ('左', 'Z'), ('己', 'J'), ('带', 'D'),
        ('年', 'N'), ('幸', 'X'), ('幻', 'H'), ('幽', 'Y'), ('广', 'G'),
        ('应', 'Y'), ('当', 'D'), ('彩', 'C'), ('心', 'X'), ('忍', 'R'),
        ('忘', 'W'), ('快', 'K'), ('忆', 'Y'), ('怒', 'N'), ('思', 'S'),
        ('性', 'X'), ('恋', 'L'), ('恐', 'K'), ('恰', 'Q'), ('意', 'Y'),
        ('我', 'W'), ('手', 'S'), ('打', 'D'), ('扔', 'R'), ('抚', 'F'),
        ('投', 'T'), ('抖', 'D'), ('抱', 'B'), ('拆', 'C'), ('拿', 'N'),
        ('指', 'Z'), ('挑', 'T'), ('挣', 'Z'), ('挥', 'H'), ('挽', 'W'),
        ('换', 'H'), ('据', 'J'), ('掉', 'D'), ('掌', 'Z'), ('排', 'P'),
        ('探', 'T'), ('接', 'J'), ('控', 'K'), ('提', 'T'), ('握', 'W'),
        ('撒', 'S'), ('撞', 'Z'), ('收', 'S'), ('改', 'G'), ('攻', 'G'),
        ('敌', 'D'), ('文', 'W'), ('斜', 'X'), ('断', 'D'), ('新', 'X'),
        ('方', 'F'), ('日', 'R'), ('时', 'S'), ('星', 'X'), ('春', 'C'),
        ('晚', 'W'), ('晨', 'C'), ('普', 'P'), ('暖', 'N'), ('暗', 'A'),
        ('暴', 'B'), ('更', 'G'), ('最', 'Z'), ('月', 'Y'), ('有', 'Y'),
        ('未', 'W'), ('本', 'B'), ('术', 'S'), ('杀', 'S'), ('来', 'L'),
        ('杯', 'B'), ('板', 'B'), ('极', 'J'), ('果', 'G'), ('枪', 'Q'),
        ('某', 'M'), ('染', 'R'), ('梦', 'M'), ('检', 'J'), ('次', 'C'),
        ('欢', 'H'), ('欲', 'Y'), ('歌', 'G'), ('止', 'Z'),
        ('正', 'Z'), ('此', 'C'), ('武', 'W'), ('死', 'S'), ('残', 'C'),
        ('殴', 'O'), ('毕', 'B'), ('气', 'Q'), ('求', 'Q'), ('永', 'Y'),
        ('没', 'M'), ('泪', 'L'), ('油', 'Y'), ('注', 'Z'), ('流', 'L'),
        ('浅', 'Q'), ('测', 'C'), ('海', 'H'), ('消', 'X'), ('深', 'S'),
        ('混', 'H'), ('清', 'Q'), ('渐', 'J'), ('渔', 'Y'), ('游', 'Y'),
        ('湖', 'H'), ('源', 'Y'), ('满', 'M'), ('演', 'Y'), ('漫', 'M'),
        ('火', 'H'), ('灭', 'M'), ('灯', 'D'), ('灰', 'H'), ('灵', 'L'),
        ('灿', 'C'), ('焰', 'Y'), ('照', 'Z'), ('燃', 'R'), ('爱', 'A'),
        ('牙', 'Y'), ('牛', 'N'), ('犬', 'Q'), ('狐', 'H'), ('独', 'D'),
        ('率', 'L'), ('王', 'W'), ('玩', 'W'), ('环', 'H'), ('现', 'X'),
        ('玛', 'M'), ('画', 'H'), ('疑', 'Y'), ('疯', 'F'), ('痛', 'T'),
        ('白', 'B'), ('百', 'B'), ('的', 'D'), ('皇', 'H'), ('皮', 'P'),
        ('监', 'J'), ('直', 'Z'), ('矛', 'M'), ('知', 'Z'), ('码', 'M'),
        ('破', 'P'), ('硬', 'Y'), ('碟', 'D'), ('神', 'S'), ('禁', 'J'),
        ('福', 'F'), ('科', 'K'), ('空', 'K'), ('穿', 'C'), ('笑', 'X'),
        ('第', 'D'), ('等', 'D'), ('箱', 'X'), ('米', 'M'), ('系', 'X'),
        ('红', 'H'), ('约', 'Y'), ('纹', 'W'), ('纯', 'C'), ('纸', 'Z'),
        ('线', 'X'), ('练', 'L'), ('组', 'Z'), ('细', 'X'), ('终', 'Z'),
        ('结', 'J'), ('绝', 'J'), ('绕', 'R'), ('绽', 'Z'), ('缩', 'S'),
        ('缺', 'Q'), ('网', 'W'), ('美', 'M'), ('翻', 'F'), ('老', 'L'),
        ('考', 'K'), ('耐', 'N'), ('聚', 'J'), ('肉', 'R'), ('臣', 'C'),
        ('自', 'Z'), ('至', 'Z'), ('致', 'Z'), ('舞', 'W'), ('航', 'H'),
        ('色', 'S'), ('花', 'H'), ('苦', 'K'), ('英', 'Y'), ('苹', 'P'),
        ('荣', 'R'), ('莫', 'M'), ('莱', 'L'), ('菲', 'F'), ('落', 'L'),
        ('薄', 'B'), ('蟹', 'X'), ('行', 'X'), ('街', 'J'), ('衰', 'S'),
        ('袋', 'D'), ('装', 'Z'), ('裤', 'K'), ('西', 'X'), ('要', 'Y'),
        ('覆', 'F'), ('见', 'J'), ('视', 'S'), ('觉', 'J'), ('角', 'J'),
        ('言', 'Y'), ('警', 'J'), ('计', 'J'), ('认', 'R'), ('让', 'R'),
        ('记', 'J'), ('许', 'X'), ('证', 'Z'), ('识', 'S'), ('话', 'H'),
        ('该', 'G'), ('语', 'Y'), ('误', 'W'), ('诱', 'Y'), ('说', 'S'),
        ('请', 'Q'), ('象', 'X'), ('豪', 'H'), ('贝', 'B'), ('败', 'B'),
        ('贪', 'T'), ('贴', 'T'), ('贵', 'G'), ('贸', 'M'), ('资', 'Z'),
        ('超', 'C'), ('跨', 'K'), ('路', 'L'), ('跳', 'T'), ('踩', 'C'),
        ('身', 'S'), ('车', 'C'), ('轨', 'G'), ('轻', 'Q'), ('输', 'S'),
        ('辛', 'X'), ('辣', 'L'), ('达', 'D'), ('迈', 'M'), ('迎', 'Y'),
        ('运', 'Y'), ('这', 'Z'), ('连', 'L'), ('迷', 'M'), ('追', 'Z'),
        ('退', 'T'), ('送', 'S'), ('适', 'S'), ('速', 'S'), ('逐', 'Z'),
        ('递', 'D'), ('通', 'T'), ('造', 'Z'), ('逛', 'G'), ('道', 'D'),
        ('遥', 'Y'), ('那', 'N'), ('都', 'D'), ('酱', 'J'), ('重', 'Z'),
        ('量', 'L'), ('金', 'J'), ('铜', 'T'), ('银', 'Y'), ('镜', 'J'),
        ('长', 'C'), ('门', 'M'), ('问', 'W'), ('间', 'J'), ('队', 'D'),
        ('防', 'F'), ('阳', 'Y'), ('阴', 'Y'),('阵', 'Z'), ('阶', 'J'),
        ('隔', 'G'), ('隧', 'S'), ('难', 'N'), ('雨', 'Y'), ('雪', 'X'),
        ('雾', 'W'), ('雷', 'L'), ('震', 'Z'), ('青', 'Q'), ('音', 'Y'),
        ('顶', 'D'), ('顺', 'S'), ('顽', 'W'), ('领', 'L'), ('题', 'T'),
        ('颜', 'Y'), ('风', 'F'), ('飞', 'F'), ('饮', 'Y'), ('首', 'S'),
        ('香', 'X'), ('马', 'M'), ('骨', 'G'), ('魂', 'H'), ('魅', 'M'),
        ('黑', 'H'), ('鼓', 'G'), ('鼠', 'S'), ('龙', 'L'),
    };

    // 手工精修表(覆盖生成表的读音):原 v0.1 曲名首字表整体保留,
    // 后续如需修正某个多音字,直接在 _entries 里加一条即可。
    private static readonly Dictionary<char, char> _overrides = BuildOverrides();

    public static char? Lookup(char c)
    {
        if (_overrides.TryGetValue(c, out var v)) return v;
        if (c >= '\u4E00' && c <= '\u9FFF')
        {
            var ch = _uroFlat[c - '\u4E00'];
            if (ch >= 'A' && ch <= 'Z') return ch;
        }
        return null;
    }

    private static char[] LoadUroFlat()
    {
        try
        {
            var asm = typeof(PinyinTable).Assembly;
            using var stream = asm.GetManifestResourceStream("BetterSort.Resources.pinyin_flat.txt")
                ?? throw new InvalidOperationException("嵌入资源 BetterSort.Resources.pinyin_flat.txt 找不到");
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().TrimEnd('\r', '\n');
            var flat = new char[0x9FFF - 0x4E00 + 1];
            // 资源长度异常(手改/损坏)时尽量前缀载入,剩下的码点按未收录处理
            for (var i = 0; i < flat.Length && i < text.Length; i++) flat[i] = text[i];
            return flat;
        }
        catch (Exception ex)
        {
            // 资源缺失 → 退化为"仅手工表可用",首字母排序仍工作(查不到落 Z 尾桶)
            MelonLogger.Warning($"[BetterSort] pinyin_flat 资源加载失败,拼音表退化:{ex.Message}");
            return new char[0x9FFF - 0x4E00 + 1];
        }
    }

    private static Dictionary<char, char> BuildOverrides()
    {
        var t = new Dictionary<char, char>(_entries.Length);
        foreach (var (ch, initial) in _entries) t[ch] = initial;
        return t;
    }
}
