using System.Collections.Generic;
using BetterSort.Sort.Comparers;

namespace BetterSort.Sort;

/// <summary>
/// 把一个 <see cref="List{SongInfo}"/> 按指定 <see cref="SortMode"/> 原地重排。
/// 每个 SortMode 都有自己默认的方向;调用方可以通过 <see cref="SettingManager.SortAscending"/>
/// 反转(Default 语义自带方向;PackDate 目前 UI 不提供反转入口,若将来允许,
/// 调用方需自行保证方向语义——审计 L5 文档一致性)。
/// </summary>
internal static class SortEngine
{
    /// <summary>
    /// 应用排序。返回的列表顺序即为应用 patch 时游戏 UI 应展示的顺序。
    /// <para>
    /// 设计要点:调用前 <paramref name="songs"/> 必须已经被游戏筛选方法填好;
    /// 调用后这一列表应原样塞回游戏 UI 数据结构。
    /// </para>
    /// <para>
    /// 包裹在 try/catch 里:.NET 5+ 检测到 IComparer 抛异常时会报
    /// "Failed to compare two elements"——这里捕获后只记录、不再向上抛,
    /// 否则整个 SortPatch.Apply 会异常退出,UI 显示完全不变。
    /// </para>
    /// </summary>
    public static void ApplySort(List<SongInfo> songs, SortMode mode, bool ascending)
    {
        if (songs is null || songs.Count < 2) return;
        if (mode == SortMode.Default) return;

        // v0.6.33:switch 移进 try——未知 mode(cfg 手改/版本降级残留)不再向上抛,
        // 打破本方法"不向上抛"的承诺;未知模式按无效配置告警并跳过。
        try
        {
            IComparer<SongInfo>? cmp = mode switch
            {
                SortMode.Achievement => new AchievementComparer(ascending),
                SortMode.Score       => new ScoreComparer(ascending),
                SortMode.Mdb50       => new Mdb50Comparer(ascending),
                SortMode.Moeb50      => new Moeb50Comparer(ascending),
                SortMode.MdScore     => new MdScoreComparer(ascending),
                SortMode.MoeScore    => new MoeScoreComparer(ascending),
                SortMode.PackDate    => new PackDateComparer(ascending),
                SortMode.FirstLetter => new FirstLetterComparer(ascending),
                SortMode.Bpm         => new BpmComparer(ascending),
                _ => null,
            };
            if (cmp == null)
            {
                MelonLogger.Warning($"[BetterSort] 未知的排序模式 {mode}(cfg 值非法?),跳过排序");
                return;
            }
            songs.Sort(cmp);
        }
        catch (System.Exception ex)
        {
            MelonLogger.Error(
                $"[BetterSort] SortEngine.ApplySort 失败 mode={mode} count={songs.Count} " +
                $"ascending={ascending} ex={ex.GetType().Name}:{ex.Message}");
            // 内层异常(被 .NET 5+ 包装)通常有 InnerException,才是 comparer 真正抛的
            if (ex.InnerException != null)
            {
                MelonLogger.Error(
                    $"[BetterSort] 内层异常 InnerException={ex.InnerException.GetType().Name}:" +
                    $"{ex.InnerException.Message}\n{ex.InnerException.StackTrace}");
            }
            // 不 rethrow——保留原顺序,玩家至少能看到曲列表(乱序但能点)
        }
    }

    /// <summary>
    /// 给定当前 SortMode 拿到"默认方向"——也就是用户没显式 toggle 过 ascending 时的方向。
    /// 用于决定 UI 显示"↓"还是"↑"。
    /// </summary>
    public static bool DefaultAscendingFor(SortMode mode) => mode switch
    {
        // 默认 = 大数字/新东西在左(前),即降序;首字母除外(A→Z 是升序)。
        SortMode.Default => false,
        SortMode.FirstLetter => true,
        _ => false,
    };

    /// <summary>
    /// UI 显示用的简短标签,例如 "达成率 ↓" / "mdb50 ↑"。
    /// Default 模式不排序,所以省略箭头,避免误导玩家以为"默认 ↓"是有序的。
    /// </summary>
    public static string FormatIndicator(SortMode mode, bool ascending)
    {
        var name = DisplayName(mode);
        if (mode == SortMode.Default) return name;
        var arrow = ascending ? "↑" : "↓";
        return $"{name} {arrow}";
    }

    public static string DisplayName(SortMode mode) => mode switch
    {
        SortMode.Default      => "默认",
        SortMode.Achievement  => "准确度",
        SortMode.Score        => "分数",
        SortMode.Mdb50        => "md定数",
        SortMode.Moeb50       => "moe定数",
        SortMode.MdScore      => "md分数",
        SortMode.MoeScore     => "moe分数",
        SortMode.PackDate     => "曲包时间",
        SortMode.FirstLetter  => "首字母",
        SortMode.Bpm          => "BPM",
        _ => mode.ToString(),
    };
}
