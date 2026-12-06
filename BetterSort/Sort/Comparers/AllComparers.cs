using System.Collections.Generic;

namespace BetterSort.Sort.Comparers;

/// <summary>
/// 按最佳达成率比较。降序默认(高在前)。
/// 未打过的曲目(<see cref="SongInfo.BestAccuracy"/> 为 null)排最后(无论升序降序)。
/// </summary>
internal sealed class AchievementComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public AchievementComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        // 用 HasAccuracy 而不是 HasRecord,避免 BestScore=有但 BestAccuracy=null
        // (例如未来 .sav 数据源只填了分数)被当作 0% 排到最后。
        if (!x.HasAccuracy && !y.HasAccuracy) return 0;
        if (!x.HasAccuracy) return 1;
        if (!y.HasAccuracy) return -1;

        var diff = x.BestAccuracy!.Value.CompareTo(y.BestAccuracy!.Value);
        if (diff != 0) return _ascending ? diff : -diff;
        // tie-breaker(审计 MEDIUM 修复):List.Sort 不稳定,同达成率按 uid 定序防跳动
        return string.CompareOrdinal(x.Uid, y.Uid);
    }
}

/// <summary>按最高分比较。降序默认。未打过排最后。</summary>
internal sealed class ScoreComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public ScoreComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        // 用 HasScore 而不是 HasRecord,避免 BestAccuracy=有但 BestScore=null
        // 被当作 0 分排到最后。
        if (!x.HasScore && !y.HasScore) return 0;
        if (!x.HasScore) return 1;
        if (!y.HasScore) return -1;

        var diff = x.BestScore!.Value.CompareTo(y.BestScore!.Value);
        if (diff != 0) return _ascending ? diff : -diff;
        // tie-breaker:同分数按 uid 定序
        return string.CompareOrdinal(x.Uid, y.Uid);
    }
}

/// <summary>
/// 按 mdb50(萝卜子 md 定数)比较。降序默认。
/// 没有 md 数据的曲目(MdRating == 0)视为未知,排在已知数据之后(不论升序降序)。
/// </summary>
internal sealed class Mdb50Comparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public Mdb50Comparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        return Mdb50Comparer.CompareBy(x, y, s => s.MdRating, _ascending);
    }

    internal static int CompareBy(
        SongInfo? x, SongInfo? y,
        System.Func<SongInfo, float> selector,
        bool ascending)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        var vx = selector(x);
        var vy = selector(y);
        var xHas = vx > 0f;
        var yHas = vy > 0f;

        // 都没有 → 平局
        if (!xHas && !yHas) return 0;
        // 都没有数据的排最后(不论升序降序)
        if (!xHas) return 1;
        if (!yHas) return -1;

        var diff = vx.CompareTo(vy);
        if (diff != 0) return ascending ? diff : -diff;
        // tie-breaker:同定数按 uid 定序(MdScore/MoeScore/Mdb50/Moeb50 共用)
        return string.CompareOrdinal(x.Uid, y.Uid);
    }
}

/// <summary>
/// 按 moeb50(musedash.moe 定数)比较。和 Mdb50Comparer 同样的未知数据兜底逻辑。
/// </summary>
internal sealed class Moeb50Comparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public Moeb50Comparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        return Mdb50Comparer.CompareBy(x, y, s => s.MoeRating, _ascending);
    }
}

/// <summary>
/// 按 md 分数(实际获得定数 = (a-a²+a⁴)×md 定数)比较。降序默认。
/// 无 md 定数或未打过的曲目(MdScore == 0)排最后。
/// </summary>
internal sealed class MdScoreComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public MdScoreComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        return Mdb50Comparer.CompareBy(x, y, s => s.MdScore, _ascending);
    }
}

/// <summary>
/// 按 moe 分数(实际获得定数 = (a-a²+a⁴)×moe 定数)比较。降序默认。
/// </summary>
internal sealed class MoeScoreComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public MoeScoreComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        return Mdb50Comparer.CompareBy(x, y, s => s.MoeScore, _ascending);
    }
}

/// <summary>
/// 按曲包上线顺序比较。降序默认(新包在前)。
/// <para>
/// 顺序键 = moe 站曲包编码(musedash.moe /albums 的 ALBUM 序号):该序号随游戏更新
/// 递增,就是曲包的实际收录顺序(基础包→可爱即正义 Vol.1→…→最新包)。
/// v0.6.34 前按 packs.json 静态日期排,但那张表的键是 Steam DLC 视角的序号,和游戏
/// <c>albumJsonIndex</c>(= moe ALBUM 序号)错位,日期挂错包,顺序必然错乱——废弃日期,
/// 直接按编码序。
/// </para>
/// <para>
/// 主键 = <see cref="SongInfo.PackUid"/>(游戏 albumJsonIndex,与 moe ALBUM 序号一致,
/// 无"未知"分支);次键 = 包内歌序号(uid 后缀,如 "0-2" 的 2)。方向只反转包序,包内
/// 固定按歌序号升序(包内顺序是 moe 的曲目表顺序,反转没有意义)。
/// </para>
/// </summary>
internal sealed class PackDateComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public PackDateComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        var diff = x.PackUid.CompareTo(y.PackUid);
        if (diff != 0) return _ascending ? diff : -diff;

        var sx = SongIndexOf(x.Uid);
        var sy = SongIndexOf(y.Uid);
        if (sx != sy) return sx.CompareTo(sy);
        // tie-breaker:List.Sort 不稳定,同曲包同序号(异常重名 uid)按 uid 定序防跳动
        return string.CompareOrdinal(x.Uid, y.Uid);
    }

    /// <summary>
    /// 取 uid 后缀的歌序号(如 "0-48" → 48)。格式异常返回 <see cref="int.MaxValue"/>,
    /// 排在该包末尾;再由 uid Ordinal 定序。
    /// </summary>
    private static int SongIndexOf(string uid)
    {
        var dash = uid.IndexOf('-');
        return dash >= 0 && int.TryParse(uid[(dash + 1)..], out var idx) && idx >= 0
            ? idx
            : int.MaxValue;
    }
}

/// <summary>
/// 按曲名首字母升序比较(A→Z)。中文走拼音首字母查表。
/// 首字母键相同时用全名 Ordinal 决胜负——List.Sort 是不稳定排序,
/// 不加次级键的话同字母歌曲每次重排顺序都会洗牌。
/// </summary>
internal sealed class FirstLetterComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public FirstLetterComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        var diff = FirstLetterKey.Compare(x.Name, y.Name);
        if (diff == 0)
        {
            // 首字母键相同(同一字母桶)时按全名排,保证确定性
            diff = string.CompareOrdinal(x.Name, y.Name);
        }
        // 升序(A→Z)才是"直觉默认",所以传入的 _ascending == false 时要反转
        return _ascending ? diff : -diff;
    }
}

/// <summary>
/// 按 BPM 比较。降序默认。
/// BPM 为 0(未知)的曲目排最后。
/// </summary>
internal sealed class BpmComparer : IComparer<SongInfo>
{
    private readonly bool _ascending;

    public BpmComparer(bool ascending) => _ascending = ascending;

    public int Compare(SongInfo? x, SongInfo? y)
    {
        if (x is null && y is null) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        var xHas = x.Bpm > 0;
        var yHas = y.Bpm > 0;

        if (!xHas && !yHas) return 0;
        if (!xHas) return 1;
        if (!yHas) return -1;

        var diff = x.Bpm.CompareTo(y.Bpm);
        if (diff != 0) return _ascending ? diff : -diff;
        // tie-breaker:同 BPM 按 uid 定序
        return string.CompareOrdinal(x.Uid, y.Uid);
    }
}