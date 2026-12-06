namespace BetterSort.Sort;

/// <summary>
/// 一首歌的完整元数据快照。每个排序 Comparer 都依赖这个类型。
/// 数据来源由 <see cref="BetterSort.Data"/> 下的几个 Repository 填充。
/// </summary>
internal sealed class SongInfo
{
    /// <summary>
    /// 歌曲 UID,格式 "{专辑序号}-{歌序号}",例如 "27-1"。
    /// 注意:后缀是歌在专辑内的序号,与难度无关;难度信息在 <see cref="Bucket"/> 上。
    /// </summary>
    public string Uid { get; init; } = string.Empty;

    /// <summary>曲名(按当前语言显示)。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>曲师(作者)。无数据为空串。</summary>
    public string Author { get; init; } = string.Empty;

    /// <summary>谱师(<see cref="Bucket"/> 对应难度的 levelDesigner)。无数据为空串。</summary>
    public string LevelDesigner { get; init; } = string.Empty;

    /// <summary>所属曲包 UID(游戏 albumJsonIndex,与 moe 站 ALBUM 序号一致)。
    /// 该序号随游戏更新递增,即曲包上线顺序——"曲包时间"排序的直接键。</summary>
    public int PackUid { get; init; }

    /// <summary>所属曲包显示名(按当前语言)。</summary>
    public string PackName { get; init; } = string.Empty;

    /// <summary>行数据所属的难度桶(萌新/高手/大触/隐藏/弹幕)。
    /// 难度筛选锁定单档时 = 锁定的桶;未锁定("全部")时 = 该曲最佳成绩所在的桶。</summary>
    public DifficultyBucket Bucket { get; init; }

    /// <summary>官方等级数字(1–12 或 "?")。未识别时为 -1。</summary>
    public int Level { get; init; } = -1;

    /// <summary>BPM(节拍)。未识别时为 0。</summary>
    public int Bpm { get; init; }

    /// <summary>md 定数(mdb50,1 位小数)。无数据时为 0。</summary>
    public float MdRating { get; init; }

    /// <summary>moe 定数(moeb50,2 位小数)。无数据时为 0。</summary>
    public float MoeRating { get; init; }

    /// <summary>md 分数:实际获得定数 = (a-a²+a⁴)×md 定数,a 为达成率(0-1)。无数据时为 0。</summary>
    public float MdScore { get; init; }

    /// <summary>moe 分数:实际获得定数 = (a-a²+a⁴)×moe 定数(moe 站 Record Performance)。无数据时为 0。</summary>
    public float MoeScore { get; init; }

    /// <summary>玩家在该桶的最佳分数。null = 未打 / 无数据,排序时排最后。</summary>
    public int? BestScore { get; init; }

    /// <summary>玩家在该桶的最佳达成率(0–100 百分比,与游戏日志 result_acc 同刻度)。
    /// null = 未打 / 无数据,排序时排最后。</summary>
    public float? BestAccuracy { get; init; }

    /// <summary>玩家是否在该桶拿到 FC。</summary>
    public bool IsFullCombo { get; init; }

    /// <summary>玩家是否在该桶拿到 AP。</summary>
    public bool IsAllPerfect { get; init; }

    /// <summary>玩家在该桶的全球位次。null = 未上榜 / 未拉取。</summary>
    public int? LeaderboardRank { get; init; }

    /// <summary>
    /// 是否玩家打过该桶(达成率或分数任一有值)。
    /// 旧版的唯一存在性标志;为兼容保留,各 Comparer 现在应优先用 HasScore/HasAccuracy。
    /// </summary>
    public bool HasRecord => HasScore || HasAccuracy;

    /// <summary>玩家是否在该桶有分数记录(0 分也算打过)。</summary>
    public bool HasScore => BestScore.HasValue;

    /// <summary>玩家是否在该桶有达成率记录(0% 也算打过)。</summary>
    public bool HasAccuracy => BestAccuracy.HasValue;
}

internal enum DifficultyBucket
{
    /// <summary>萌新。</summary>
    Easy = 0,

    /// <summary>高手。</summary>
    Hard = 1,

    /// <summary>大触。</summary>
    Master = 2,

    /// <summary>隐藏(≥Lv52 解锁等)。</summary>
    Hidden = 3,

    /// <summary>弹幕(东方联动)。</summary>
    Danmaku = 4,
}