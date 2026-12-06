namespace BetterSort.Sort;

/// <summary>
/// 排序模式。数字顺序就是 F8 热键循环顺序。
/// 索引号保持稳定，新增枚举请追加到末尾，不要改已有项的序号（持久化值依赖序号）。
/// </summary>
internal enum SortMode
{
    /// <summary>透传官方排序，不动列表。</summary>
    Default = 0,

    /// <summary>按玩家最佳达成率降序。未打过的曲目排最后。</summary>
    Achievement = 1,

    /// <summary>按玩家最佳分数降序。未打过的曲目排最后。</summary>
    Score = 2,

    /// <summary>按 mdb50（萝卜子 md 定数，1 位小数）降序。</summary>
    Mdb50 = 3,

    /// <summary>按 moeb50（musedash.moe 定数，2 位小数）降序。</summary>
    Moeb50 = 4,

    /// <summary>按曲包上线顺序降序(moe 曲包编码序,即 albumJsonIndex / moe ALBUM 序号),
    /// 最新包排最左。v0.6.34 起不再用 packs.json 的静态日期表(键位与游戏索引错位)。</summary>
    PackDate = 5,

    /// <summary>按曲名首字母升序（A→Z）。中文用拼音首字母。</summary>
    FirstLetter = 6,

    /// <summary>按 BPM 降序。</summary>
    Bpm = 7,

    /// <summary>按 md 分数（实际获得定数 = f(达成率, md 定数)）降序。</summary>
    MdScore = 8,

    /// <summary>按 moe 分数（实际获得定数 = (a-a²+a⁴)×moe 定数）降序。</summary>
    MoeScore = 9,
}