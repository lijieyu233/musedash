using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BetterSort.Sort;

namespace BetterSort.Data;

/// <summary>
/// 从游戏本地日志解析出每首歌每个难度的最佳成绩。
/// <para>
/// 游戏每次玩都会在 <c>%LocalAppData%Low\PeroPeroGames\MuseDash\Logs\</c> 写日志,
/// 含类似 <c>with data: {"music_uid":"43-53","music_difficulty":3,"result_acc":99.02,
/// "result_score":769334,"result_full_combo":true,"result_finished":true,...}</c> 的事件。
/// </para>
/// <para>
/// 我们扫所有日志,提取每首 (music_uid, music_difficulty-1) 的最佳分数/达成率/FC,缓存到
/// <c>%MuseDash%/UserData/BetterSort/scores.json</c>,然后 ScoreRepository 读它。
/// </para>
/// <para>
/// 局限:日志可能被玩家手动清理/不写盘(比如 Steam Cloud 同步覆盖)。所以这是
/// "尽力而为" 的数据源;真正的权威数据在 .sav 里(OdinSerializer 格式,需要额外
/// 依赖,留到 v1.x)。
/// </para>
/// </summary>
internal static class LogScoreParser
{
    /// <summary>
    /// 游戏账号 ID(登录事件写进日志,形如 "account_id":"&lt;hex&gt;")。
    /// 实测该 ID 即 musedash.moe 的 player id——moe 排名数据源的钥匙。
    /// 每次 <see cref="ParseAll"/> 调用前会清空强制重扫——
    /// 启动时若登录事件不在最早日志里(Steam 缓存启动、其它 mod 抢先读),
    /// 第一次扫描会丢,后续扫描会重新提取。
    /// </summary>
    // H3 修复:volatile 保证后台 HTTP 回调线程(MoeRankRepository.RefreshAsyncCore)
    // 读到最新值;否则跨线程可能拿到 stale null 导致 moe 排名静默丢账号 ID。
    private static volatile string? _accountId;
    public static string? AccountId => _accountId;

    // 账号 ID 找不到时的全扫退避(v0.6.33):纯离线账号/日志里没有登录事件的玩家,
    // 每次 ParseAll 都全量重扫所有日志纯浪费。首轮扫过后按 8 轮退避重试——日志会
    // 在游玩中持续追加,登录事件可能晚些出现,完全放弃会永久丢 moe 数据源。
    // 仅主线程(ParseAll 路径)访问,无需加锁。
    private static int _roundsSinceAccountScan = int.MaxValue; // 首次必扫
    private static int _lastAccountScanFileCount = -1;

    /// <summary>
    /// 独立扫一次所有日志,只找账号 ID(v0.6.17):不走增量/缓存——账号 ID 是常量,
    /// 一旦找到就不变,全量扫一次确保拿到。和成绩扫描并行调用,失败的日志不会污染。
    /// </summary>
    public static void ExtractAccountId()
    {
        if (!string.IsNullOrEmpty(AccountId)) return;
        try
        {
            if (!Directory.Exists(LogsDir)) return;
            var logFiles = Directory.GetFiles(LogsDir, "*.log");
            // 退避:距上次全扫不足 8 轮且没有新日志文件时跳过
            // (新文件可能带着新写入的登录事件,立即重扫)
            if (_roundsSinceAccountScan < 8 && logFiles.Length == _lastAccountScanFileCount)
            {
                _roundsSinceAccountScan++;
                return;
            }
            _roundsSinceAccountScan = 0;
            _lastAccountScanFileCount = logFiles.Length;
            // 优先扫新文件(账号 ID 通常是玩家最近的登录)
            Array.Sort(logFiles, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
            foreach (var log in logFiles)
            {
                try
                {
                    using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    string? line;
                    while ((line = sr.ReadLine()) is not null)
                    {
                        // 实际日志键是 ThinkingData 风格的 "#account_id"(实测样本:
                        // {"#type":"user_uniq_append",...,"#account_id":"<32hex>"}),
                        // 不能带前导引号匹配,否则永远搜不到(v0.6.23- 的 bug)
                        var accIdx = line.IndexOf("account_id\":\"", StringComparison.Ordinal);
                        if (accIdx < 0) continue;
                        var start = accIdx + "account_id\":\"".Length;
                        var end = line.IndexOf('"', start);
                        // 长度 32(MD5/UUID)+ 内容必须是 hex(v0.6.28 审计修复):日志损坏
                        // 或其他工具写入的 32 个任意字符会被直接拼进 moe API 的请求 URL,
                        // 含 / ? # 时路径被改写 → 每次进选曲重试都 404,排名功能静默永久失效
                        if (end > start && end - start == 32 && IsAsciiHex(line, start, end))
                        {
                            // volatile 字段的赋值有 release fence,保证后台 HTTP 线程立即可见
                            _accountId = line[start..end];
                            MelonLogger.Msg($"[BetterSort] 从 {Path.GetFileName(log)} 提取到账号 ID");
                            return;
                        }
                    }
                }
                catch { /* 单个文件读不动继续下一个 */ }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 提取账号 ID 失败:{ex.Message}");
        }
    }

    private static bool IsAsciiHex(string s, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var c = s[i];
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static readonly string LogsDir =
        Path.Combine(
            // Muse Dash 用 Unity 的 persistentDataPath,对应 Windows 的 LocalLow
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low",
            "PeroPeroGames", "MuseDash", "Logs");

    /// <summary>
    /// 上一次 <see cref="ParseAll"/> 是否扫到了新日志内容(mtime 前进/全量重建)。
    /// v0.6.28 性能:ScoreRepository.Refresh 据此决定是否失效 SongInfo 构建缓存——
    /// 进/出详情页等高频路径没有新日志时不再触发全曲库重建。
    /// </summary>
    public static bool LastScanFoundNewData { get; private set; }

    /// <summary>
    /// 解析所有日志,返回每首 (musicUid, bucket) 的最佳成绩字典。
    /// 第二次调用直接读缓存（缓存版本不匹配时自动全量重扫,见 CacheVersion）。
    /// </summary>
    public static Dictionary<string, ScoreEntry> ParseAll(out DateTime lastLogTime)
    {
        lastLogTime = DateTime.MinValue;
        // 账号 ID 不主动清空(v0.6.24 修复):清空 + 立即调 ExtractAccountId 是无意义的原子操作,
        // 反而可能与后台线程对 _accountId 的读发生 happens-before 错位。ExtractAccountId
        // 找到即早退,没找到时(早期日志没登录事件)下次 ParseAll 再调重试;
        // _accountId 是 volatile,赋值跨线程立即可见,清空它也跨线程立即清空——
        // —— 一旦玩家后台 HTTP 任务(MoeRankRepository.RefreshAsyncCore)正拿着
        // 旧值,清空会让任务凭"未知账号 ID"退掉,等于 silently lose 一次。
        ExtractAccountId();
        // 物量种子(升级后首次:notes 缓存为空)——增量扫描会跳过旧日志文件,
        // 历史里的 FC 游玩与榜内记录只在这次全量种子扫描里捞
        if (ChartNotesRepository.NeedsFullSeed) SeedChartTotalsFromAllLogs();
        var cachePath = ScoreRepository.CacheDir != null
            ? Path.Combine(ScoreRepository.CacheDir, "scores.json")
            : null;

        // 先读缓存(若存在)+ 应用增量扫:把 lastLogTime 后新增的日志合并进缓存
        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                var json = File.ReadAllText(cachePath, Encoding.UTF8);
                var cached = JsonSerializer.Deserialize<ScoresCacheFile>(json);
                // Scores 显式为 null 的烂缓存视为损坏(否则 null 一路传播:扫描逐文件 NRE、
                // 增量跳过后 merged 永远是 null、烂结果还会被写回缓存,永久卡死成绩数据)
                if (cached is not null && cached.Scores is not null && cached.CacheVersion == ScoresCacheFile.CurrentCacheVersion)
                {
                    // 增量扫:跳过所有 LastWriteTimeUtc <= 水位的旧文件。
                    // 水位中毒自愈(v0.6.33 修复:旧钳制分支自愈不了自己):旧版未来 mtime
                    // 会把水位推进未来,钳回当前时间后 since=now → 所有历史文件被增量判定
                    // 跳过、newLast<=since 恒不写回 → 下轮读到同一个中毒值,永久冻结。
                    // 钳制发生时本轮按全量重扫处理(合并是幂等择优,重扫无副作用),
                    // 并无条件写回 sane 水位,把缓存里的中毒值一并修掉。
                    var since = cached.LastLogTime;
                    var nowUtc = DateTime.UtcNow;
                    var waterClamped = false;
                    if (since > nowUtc)
                    {
                        MelonLogger.Warning($"[BetterSort] scores.json 日志水位在未来({since:O},时钟回拨/备份还原?),本轮全量重扫并修复水位");
                        since = nowUtc;
                        waterClamped = true;
                    }
                    var merged = ScanAllLogs(cached.Scores, waterClamped ? DateTime.MinValue : since, out var newLast);
                    lastLogTime = newLast;
                    LastScanFoundNewData = waterClamped || newLast > since;

                    // 有新文件被扫过(或本轮修复了中毒水位)才写回缓存
                    if (waterClamped || newLast > since)
                    {
                        TryWriteCacheAtomic(cachePath, new ScoresCacheFile
                        {
                            CacheVersion = ScoresCacheFile.CurrentCacheVersion,
                            LastLogTime = waterClamped ? nowUtc : newLast,
                            Scores = merged,
                        });
                    }

                    return merged;
                }
                // 缓存不存在/损坏或版本不匹配（v0.4.1 及以前按"uid 序号后缀"做键,
                // v0.4.2 起按 music_difficulty-1 做 0 基难度键,键空间不兼容）→ 走全扫重建
            }
            catch { /* 缓存坏了走全扫 */ }
        }

        // 缓存不可用 → 全扫
        var result = ScanAllLogs(new Dictionary<string, ScoreEntry>(), DateTime.MinValue, out lastLogTime);
        LastScanFoundNewData = true;

        // 写缓存
        if (cachePath is not null)
        {
            TryWriteCacheAtomic(cachePath, new ScoresCacheFile
            {
                CacheVersion = ScoresCacheFile.CurrentCacheVersion,
                LastLogTime = lastLogTime,
                Scores = result,
            });
        }

        return result;
    }

    /// <summary>
    /// 全量物量种子扫描(v0.6.25):notes.json 缓存为空(升级后首次)时,
    /// 把全部日志里的 FC 游玩与榜内 miss==0 记录的物量捞一遍。之后增量扫描
    /// (新文件)即可持续补充,不再全量。只处理含特征字段的行,成本可控。
    /// </summary>
    private static void SeedChartTotalsFromAllLogs()
    {
        try
        {
            if (!Directory.Exists(LogsDir)) return;
            var logFiles = Directory.GetFiles(LogsDir, "*.log");
            foreach (var log in logFiles)
            {
                try
                {
                    using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    string? line;
                    while ((line = sr.ReadLine()) is not null)
                        ProcessLineForChartTotals(line);
                }
                catch { /* 单个文件读不动继续下一个 */ }
            }
            MelonLogger.Msg($"[BetterSort] 物量种子扫描完成:{ChartNotesRepository.Count} 条");
            // 种子结论登记:0 观测时后续 Refresh 不再重复全量种子(历史日志不会回写)
            ChartNotesRepository.MarkSeedResult(ChartNotesRepository.Count > 0);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 物量种子扫描失败:{ex.Message}");
        }
    }

    /// <summary>物量提取的特征过滤:榜内记录行(miss 字段)或本人 FC 成绩行。</summary>
    private static void ProcessLineForChartTotals(string line)
    {
        var isLb = line.Contains("\"miss\":", StringComparison.Ordinal);
        var isOwnFc = line.Contains("\"result_full_combo\":true", StringComparison.Ordinal);
        if (!isLb && !isOwnFc) return;

        const string Prefix = "with data: ";
        var idx = line.IndexOf(Prefix, StringComparison.Ordinal);
        if (idx < 0) return;
        var jsonStart = idx + Prefix.Length;
        var jsonEnd = FindJsonEnd(line, jsonStart);
        if (jsonEnd < 0) return;

        try
        {
            var json = line.Substring(jsonStart, jsonEnd - jsonStart);
            if (isLb)
            {
                using var doc = JsonDocument.Parse(json);
                CollectMissZeroTotals(doc.RootElement);
            }
            if (isOwnFc)
            {
                // v0.6.33:payload 可能是顶层对象或顶层数组(见 FindJsonEnd),按实际形态解析
                if (json.TrimStart().StartsWith('['))
                {
                    var entries = JsonSerializer.Deserialize<List<PlayLogEntry>>(json);
                    foreach (var e in entries ?? new List<PlayLogEntry>()) OfferOwnFcTotal(e);
                }
                else
                {
                    OfferOwnFcTotal(JsonSerializer.Deserialize<PlayLogEntry>(json));
                }
            }
        }
        catch { /* 单行解析失败不影响其他行 */ }
    }

    /// <summary>本人 FC 游玩 = 谱面物量真值:一次不破连击的连击数即总物量。</summary>
    private static void OfferOwnFcTotal(PlayLogEntry? entry)
    {
        if (entry is null || !entry.result_finished || !entry.result_full_combo) return;
        if (string.IsNullOrEmpty(entry.music_uid)) return;
        if (entry.music_difficulty < 1 || entry.music_difficulty > 5) return;
        ChartNotesRepository.OfferTotal(entry.music_uid, entry.music_difficulty - 1, entry.result_combo);
    }

    /// <summary>
    /// 扫描日志目录,把 <paramref name="since"/> 之后修改过的日志文件解析进
    /// <paramref name="acc"/>(增量合并),返回合并后的字典。
    /// </summary>
    private static Dictionary<string, ScoreEntry> ScanAllLogs(
        Dictionary<string, ScoreEntry> acc, DateTime since, out DateTime lastLogTime)
        => ScanLogDirectory(LogsDir, acc, since, out lastLogTime);

    internal static Dictionary<string, ScoreEntry> ScanLogDirectory(
        string logsDir, Dictionary<string, ScoreEntry> acc, DateTime since, out DateTime lastLogTime)
    {
        lastLogTime = since;
        if (!Directory.Exists(logsDir))
        {
            MelonLogger.Warning($"[BetterSort] 日志目录不存在:{logsDir}");
            return acc;
        }

        var logFiles = Directory.GetFiles(logsDir, "*.log");
        // 按修改时间从旧到新
        Array.Sort(logFiles, (a, b) => File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));

        foreach (var log in logFiles)
        {
            try
            {
                var lastWrite = File.GetLastWriteTimeUtc(log);
                // 未来 mtime 钳制(v0.6.28 审计修复):时钟回拨/Steam Cloud 还原可能带来
                // > UtcNow 的时间戳,直接采纳会把水位推进未来——此后所有文件(含正在
                // 追加的当日日志)都满足 lastWrite <= 水位被跳过,新成绩/FC 标记静默冻结。
                // 未来戳按当前时间对待:该文件本轮照常扫描,水位也停在现在。
                var nowUtc = DateTime.UtcNow;
                if (lastWrite > nowUtc)
                {
                    MelonLogger.Warning($"[BetterSort] 日志 mtime 在未来,按当前时间处理:{Path.GetFileName(log)}");
                    lastWrite = nowUtc;
                }
                // 增量扫:跳过已被旧缓存覆盖的文件。留 2 秒余量:游戏正在写的日志
                // 在 Windows 上 mtime 可能滞后,严格 <= 会把"扫完后又追加"的那段
                // 永久跳过;合并是幂等择优,多扫无副作用
                // Full scans use DateTime.MinValue, which cannot be shifted backwards.
                var cutoff = since.Ticks >= TimeSpan.TicksPerSecond * 2
                    ? since.AddSeconds(-2)
                    : DateTime.MinValue;
                if (lastWrite <= cutoff) continue;
                if (lastWrite > lastLogTime) lastLogTime = lastWrite;
                ScanOneLog(log, acc);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[BetterSort] 读日志失败 {log}:{ex.Message}");
            }
        }

        MelonLogger.Msg($"[BetterSort] 日志扫描完成:{logFiles.Length} 个文件,{acc.Count} 条最佳成绩");
        return acc;
    }

    /// <summary>
    /// 用 brace depth 跟踪 JSON 边界,正确处理"字段里包含花括号"和"字段里包含
    /// 转义引号"的边界情况。比 naive IndexOf("\"}") 鲁棒得多。
    /// </summary>
    private static void ScanOneLog(string path, Dictionary<string, ScoreEntry> acc)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            const string Prefix = "with data: ";
            var idx = line.IndexOf(Prefix, StringComparison.Ordinal);
            if (idx < 0) continue;

            var jsonStart = idx + Prefix.Length;
            var jsonEnd = FindJsonEnd(line, jsonStart);
            if (jsonEnd < 0) continue;

            var json = line.Substring(jsonStart, jsonEnd - jsonStart);
            // v0.6.26 合并:榜内记录扫描与本人成绩扫描共用同一份 json 字符串。
            // 之前榜内走 ScanLineForChartTotals 会再 FindJsonEnd 一次 + JsonDocument
            // 重新解析——榜内事件没 result_score 但有 miss,过滤提前会让榜内漏掉。
            if (line.Contains("\"miss\":", StringComparison.Ordinal))
            {
                // v0.6.33:JsonDocument 必须 Dispose(池化缓冲靠 Dispose 归还),
                // 与上方 ProcessLineForChartTotals 的 using 写法对齐
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    CollectMissZeroTotals(doc.RootElement);
                }
                catch { /* 单行解析失败不影响其他行 */ }
            }

            if (!json.Contains("\"result_score\"")) continue;

            try
            {
                // v0.6.33:payload 按实际形态解析(顶层对象 / 顶层数组);单条失败不放弃整行
                if (json.TrimStart().StartsWith('['))
                {
                    var entries = JsonSerializer.Deserialize<List<PlayLogEntry>>(json);
                    if (entries != null)
                        foreach (var e in entries) AccumulatePlayEntry(e, acc);
                }
                else
                {
                    AccumulatePlayEntry(JsonSerializer.Deserialize<PlayLogEntry>(json), acc);
                }
            }
            catch { /* 单行解析失败不影响其他行 */ }
        }
    }

    private static void AccumulatePlayEntry(PlayLogEntry? entry, Dictionary<string, ScoreEntry> acc)
    {
        if (entry is null) return;
        if (!entry.result_finished) return; // 没通关不计
        if (string.IsNullOrEmpty(entry.music_uid)) return;

        // 关键:游戏日志的 music_difficulty 是 1 基难度(1=萌新 2=高手 3=大触 4=隐藏 5=弹幕,
        // 玩家 4202 条日志样本实证:值域 {1..4},74% 为 3=大触,0 从不出现;若按 0 基解读,
        // 3 会变成"隐藏",与实际玩法分布矛盾)。
        // BetterSort 内部 DifficultyBucket 是 0 基,所以这里 -1 映射。
        // 注意:music_uid 末尾的 "-N" 是"歌在专辑内的序号"(可以到 53),与难度无关——
        // moe API（["43-53",3,...] 行,难度是独立字段）和 MusicInfo 单条含
        // callBackDifficulty1..5 都证明了这一点,不能用 uid 后缀当难度。
        if (entry.music_difficulty < 1 || entry.music_difficulty > 5) return;
        var bucket = (DifficultyBucket)(entry.music_difficulty - 1);

        // 本人 FC 游玩 = 该谱面物量真值:一次不破连击的连击数就是总物量。
        // 存档不带 FC 位(SavedSongResult 只有 7 个字段,无 miss/isFc),
        // RuntimeScoreSource 靠"最佳 combo == 物量"重建历史 FC,物量从这里来。
        if (entry.result_full_combo)
            ChartNotesRepository.OfferTotal(entry.music_uid, (int)bucket, entry.result_combo);

        var key = $"{entry.music_uid}-{(int)bucket}";
        if (!acc.TryGetValue(key, out var existing))
        {
            acc[key] = new ScoreEntry
            {
                BestScore = entry.result_score,
                BestAccuracy = entry.result_acc,
                IsFullCombo = entry.result_full_combo,
                // Note: 日志里没 isPerfect 字段 —— AP 状态无法从这里获得
                IsAllPerfect = false,
                PlayedAt = DateTime.UtcNow,
            };
        }
        else
        {
            // 双键择优:分数取最高、达成率取最高、FC 取或。
            // 旧版只按分数比较,会让"低分高达成率"的记录被丢掉,
            // 达成率列显示的其实是"最高分那一把"的达成率。
            var changed = false;
            if (entry.result_score > (existing.BestScore ?? int.MinValue))
            {
                existing.BestScore = entry.result_score;
                changed = true;
            }
            if (entry.result_acc > (existing.BestAccuracy ?? float.MinValue))
            {
                existing.BestAccuracy = entry.result_acc;
                changed = true;
            }
            if (entry.result_full_combo && !existing.IsFullCombo)
            {
                existing.IsFullCombo = true;
                changed = true;
            }
            if (changed) existing.PlayedAt = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 从榜内记录行(miss/combo 字段,来自排行榜同步事件)提取谱面物量:
    /// miss==0 的记录 combo 即该谱面总物量。payload 可能是 rank.detail(单条)
    /// 或 result 列表(多条),用 JsonDocument 递归遍历所有含
    /// music_uid+music_difficulty+miss+combo 的对象。
    /// </summary>
    private static void CollectMissZeroTotals(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("music_uid", out var u) && u.ValueKind == JsonValueKind.String &&
                    element.TryGetProperty("miss", out var m) && m.ValueKind == JsonValueKind.Number &&
                    element.TryGetProperty("combo", out var c) && c.ValueKind == JsonValueKind.Number)
                {
                    var uid = u.GetString();
                    if (m.GetInt32() == 0 && !string.IsNullOrEmpty(uid))
                    {
                        // 榜内记录 difficulty 与本人成绩事件同为 1 基
                        var diff = element.TryGetProperty("music_difficulty", out var d) && d.ValueKind == JsonValueKind.Number
                            ? d.GetInt32() - 1
                            : -1;
                        if (diff >= 0 && diff <= (int)DifficultyBucket.Danmaku)
                            ChartNotesRepository.OfferTotal(uid, diff, c.GetInt32());
                    }
                }
                foreach (var child in element.EnumerateObject())
                    CollectMissZeroTotals(child.Value);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectMissZeroTotals(item);
                break;
        }
    }

    /// <summary>
    /// 从 jsonStart 起扫描,跳过字符串字面量和转义,找到与 jsonStart 处载荷配对的
    /// 闭合括号('}' 或 ']')。支持顶层为对象或数组(v0.6.33:旧版只认 '{' 配对,
    /// 顶层数组载荷会被截断到第一个元素)。返回闭合括号之后的位置。失败返回 -1。
    /// <para>
    /// JSON 转义集合(per RFC 8259 §7):<c>" \ / b f n r t u</c>。任意一个反斜杠后跟这些字符,
    /// 下一个字符的都被消费——但不影响字符串态机(因为只有引号才会触发态切换)。
    /// 这里用紧凑的实现:遇到 <c>\\</c> 时,无脑把下一个字符的"是不是字符串边界"的判断推迟一格;
    /// 即便下一个不是转义符(例如 <c>\\/</c>),也只是把 `/` 当成普通字符而已,正确。
    /// </para>
    /// <para>
    /// 真正的坑在 <c>\\\"</c>(反斜杠 + 转义引号 + 实际引号):三字符里前两个先成 escape 对,
    /// 第三个引号才是真边界。本实现对此正确:第一次 <c>\\</c> → escape=true;消费 `\`;
    /// 第二次 <c>\\</c> → escape=true;消费 `\`;
    /// 第三次 `"` → escape=true 路径直接跳过(不会关闭 inString)。
    /// </para>
    /// </summary>
    private static int FindJsonEnd(string line, int jsonStart)
    {
        var depth = 0;
        var inString = false;
        var escape = false;
        var started = false;
        var closeChar = '}';
        for (var i = jsonStart; i < line.Length; i++)
        {
            var c = line[i];
            // 在 inString 里:看到 \ 就推迟一格;下一个字符是什么都不影响态判断。
            if (inString)
            {
                if (escape) { escape = false; continue; }
                if (c == '\\') { escape = true; continue; }
                if (c == '"') inString = false;
                continue;
            }
            // 在 inString 外:只看结构字符与字符串开始
            if (c == '"') { inString = true; continue; }
            if (!started)
            {
                // 结构起点决定配对类型:顶层对象用 {},顶层数组用 [];起点前的
                // 空白等杂散字符忽略
                if (c == '{') { closeChar = '}'; depth = 1; started = true; }
                else if (c == '[') { closeChar = ']'; depth = 1; started = true; }
                continue;
            }
            if (c == closeChar)
            {
                depth--;
                if (depth == 0) return i + 1;
                if (depth < 0) return -1;
            }
            else if (c == (closeChar == '}' ? '{' : '['))
            {
                depth++;
            }
        }
        return -1;
    }

    private static void TryWriteCacheAtomic(string cachePath, ScoresCacheFile cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });

            // 原子写:写到 .tmp 后 File.Replace,游戏退出打断不会留坏文件
            var tmp = cachePath + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            if (File.Exists(cachePath))
            {
                File.Replace(tmp, cachePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, cachePath);
            }
        }
        catch (Exception ex)
        {
            // tmp 清理(审计 L8 修复:留着会让下次写覆盖前 WriteAllText 抛异常,
            // scores.json 永久更新失败);与 DifficultyRepository 的原子写对齐
            try
            {
                var tmp = cachePath + ".tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { }
            MelonLogger.Warning($"[BetterSort] scores.json 写缓存失败:{ex.Message}");
        }
    }

    // ---- DTO ----

    private sealed class PlayLogEntry
    {
        [JsonPropertyName("music_uid")] public string music_uid { get; set; } = string.Empty;
        [JsonPropertyName("music_difficulty")] public int music_difficulty { get; set; }
        [JsonPropertyName("result_finished")] public bool result_finished { get; set; }
        [JsonPropertyName("result_acc")] public float result_acc { get; set; }
        [JsonPropertyName("result_score")] public int result_score { get; set; }
        [JsonPropertyName("result_combo")] public int result_combo { get; set; }
        [JsonPropertyName("result_full_combo")] public bool result_full_combo { get; set; }
    }

    public sealed class ScoreEntry
    {
        [JsonPropertyName("best_score")] public int? BestScore { get; set; }
        [JsonPropertyName("best_accuracy")] public float? BestAccuracy { get; set; }
        [JsonPropertyName("is_full_combo")] public bool IsFullCombo { get; set; }
        [JsonPropertyName("is_all_perfect")] public bool IsAllPerfect { get; set; }
        [JsonPropertyName("played_at")] public DateTime PlayedAt { get; set; }
    }

    private sealed class ScoresCacheFile
    {
        // v2: 键从"uid 序号后缀"改为"music_difficulty-1"(0 基难度),键空间不兼容,
        // 版本不匹配时放弃旧缓存做全量重扫。
        public const int CurrentCacheVersion = 2;

        [JsonPropertyName("cache_version")] public int CacheVersion { get; set; }

        [JsonPropertyName("last_log_time")] public DateTime LastLogTime { get; set; }

        [JsonPropertyName("scores")] public Dictionary<string, ScoreEntry> Scores { get; set; } = new();
    }
}
