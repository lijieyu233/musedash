using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BetterSort.Sort;

namespace BetterSort.Data;

/// <summary>
/// 在线定数数据源(md / moe)+ 本地 JSON 缓存。
/// <para>
/// 数据流:
/// </para>
/// <list type="bullet">
///   <item>md 定数(mdb50,1 位小数):萝卜子(RobokoBOT)。当前未直接拉取,
///         因为 BOT 自身是 QQ bot,没暴露公开 API。v0.4 时再补上。</item>
///   <item>moe 定数(moeb50,2 位小数):<c>https://api.musedash.moe/diffdiff</c>,
///         一次返回所有曲目所有难度的定数。字段:<c>[uid, difficulty, level, absolute, relative]</c>,
///         缓存键 <c>{musicUid}-{bucketIndex}</c>,值是 <c>relative</c>。</item>
/// </list>
/// <para>
/// 本地缓存位于 <c>%MuseDash%/UserData/BetterSort/md.json</c> 和 <c>moe.json</c>。
/// 离线时完全使用缓存,保证排序 mod 永远可用。
/// </para>
/// </summary>
internal static class DifficultyRepository
{
    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(2),  // moe API 可能较慢
        DefaultRequestHeaders = { { "User-Agent", $"BetterSort/{MelonBuildInfo.ModVersion} (Muse Dash Mod)" } },
    };

    // volatile 保证 threadpool 续延赋值后,主线程 SortPatch 立刻可见
    private static volatile Dictionary<string, float> _mdCache = new();      // key = "{musicUid}-{bucketIndex}"
    private static volatile Dictionary<string, float> _moeCache = new();

    // _loaded 必须 sticky:失败后不应重试,否则每首歌每次过滤都重读 + 重抛 + 重打日志
    private static volatile bool _loaded;
    private static volatile bool _loadFailed;

    public static string CacheDir =>
        Path.Combine(MelonEnvironment.UserDataDirectory, "BetterSort");

    public sealed class CacheFile
    {
        [JsonPropertyName("updated_at")]
        public DateTime UpdatedAt { get; set; }

        [JsonPropertyName("ratings")]
        public Dictionary<string, float> Ratings { get; set; } = new();
    }

    public static void Load()
    {
        if (_loaded || _loadFailed) return;
        try
        {
            Directory.CreateDirectory(CacheDir);
            _moeCache = LoadCacheFile("moe.json");
            _mdCache = LoadMdRatings();
        }
        catch (Exception ex)
        {
            _loadFailed = true; // sticky:失败一次后不再重试
            MelonLogger.Error($"[BetterSort] DifficultyRepository 加载缓存失败:{ex.Message}");
        }
        finally
        {
            // 无论成功失败,加载路径不再走第二次
            _loaded = true;
        }
    }

    /// <summary>
    /// 给定 (musicUid, bucket) 返回 md 定数。0 = 未知。
    /// </summary>
    public static float GetMdRating(string musicUid, DifficultyBucket bucket)
    {
        if (!_loaded) Load();
        var key = $"{musicUid}-{(int)bucket}";
        return _mdCache.TryGetValue(key, out var v) ? v : 0f;
    }

    /// <summary>同上,moe 版。</summary>
    public static float GetMoeRating(string musicUid, DifficultyBucket bucket)
    {
        if (!_loaded) Load();
        var key = $"{musicUid}-{(int)bucket}";
        return _moeCache.TryGetValue(key, out var v) ? v : 0f;
    }

    /// <summary>
    /// 异步刷新两个数据源。完成后写本地缓存。
    /// 不抛异常(HTTP 失败 → 保留旧缓存)。
    /// </summary>
    public static async Task RefreshAsync(bool force)
    {
        if (!force && !NeedsRefresh()) return;

        try
        {
            var moeTask = FetchMoeRatingsAsync();
            var mdTask = FetchMdRatingsAsync();
            await Task.WhenAll(moeTask, mdTask);

            var moeNew = await moeTask;
            var mdNew = await mdTask;

            if (moeNew is { Count: > 0 })
            {
                _moeCache = moeNew;
                SaveCacheFileAtomic("moe.json", moeNew);
                Patches.SortPatch.InvalidateSongCache(); // v0.6.28:定数入库后行缓存重建(线程池续延,引用赋值原子)
            }

            if (mdNew is { Count: > 0 })
            {
                _mdCache = mdNew;
                SaveCacheFileAtomic("md.json", mdNew);
                Patches.SortPatch.InvalidateSongCache();
            }

            MelonLogger.Msg($"[BetterSort] 定数缓存刷新完成:md={_mdCache.Count} moe={_moeCache.Count}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 定数在线刷新失败,保留旧缓存:{ex.Message}");
        }
    }

    private static bool NeedsRefresh()
    {
        // 只按 moe.json 判过期:它是唯一有在线数据源的文件。
        // 旧版还检查 md.json 的年龄,但 md 数据源没实现、md.json 永不更新,
        // 导致 age 永远 > 24h,首次启动一天后每次开游戏都会白请求一次 moe API。
        var moeFile = Path.Combine(CacheDir, "moe.json");
        if (!File.Exists(moeFile)) return true;
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(moeFile);
        return age > TimeSpan.FromHours(24);
    }

    private static Dictionary<string, float> LoadCacheFile(string name)
    {
        var path = Path.Combine(CacheDir, name);
        if (!File.Exists(path)) return new Dictionary<string, float>();
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var cache = JsonSerializer.Deserialize<CacheFile>(json);
            return cache?.Ratings ?? new Dictionary<string, float>();
        }
        catch (Exception ex)
        {
            // 损坏的缓存:打日志 + rename 到 .corrupt,下次 RefreshAsync 会重建
            MelonLogger.Warning($"[BetterSort] {name} 反序列化失败:{ex.Message}");
            TryQuarantineCorruptCache(path);
            return new Dictionary<string, float>();
        }
    }

    /// <summary>
    /// 加载 md 定数。候选来源(取文件更新时间较新者优先,解析失败逐级回退):
    /// <list type="number">
    ///   <item><c>UserData/Euterpe/vanilla-table.json</c>(v0.6.36):Euterpe mod 的萝卜子
    ///         定数表缓存,随 Euterpe 自动更新,与罗卜子/Euterpe 网站同源同版本——
    ///         md 全局排名要对齐网站口径,定数表也应以它为准。格式:
    ///         <c>{"version":N,"stamp":"…","constants":{"{uid}": ["萌新md",…], …}}</c>。</item>
    ///   <item><c>md-source.json</c>(萝卜子原始导出格式,用户直接拖进来即可):
    ///         <c>{"{uid}": ["萌新md","高手md","大触md","隐藏md","弹幕md"], ...}</c>,
    ///         数组下标 = 0 基难度,"0"/缺项 = 无数据(与 moe diffdiff 交叉验证:5-3 第 4 项 9.4 ≈ moe 隐藏 9.43)。</item>
    ///   <item><c>md.json</c>(本 mod 的规范格式,由转换/旧缓存生成)。</item>
    /// </list>
    /// </summary>
    private static Dictionary<string, float> LoadMdRatings()
    {
        var euterpe = Path.Combine(MelonEnvironment.UserDataDirectory, "Euterpe", "vanilla-table.json");
        var source = Path.Combine(CacheDir, "md-source.json");
        // 两份都在时取更新的:vanilla-table 随 Euterpe 启动自动刷新,一般比手动拖的
        // md-source 新;用户刚拖进新表则尊重用户
        var tryEuterpeFirst = true;
        try
        {
            if (File.Exists(euterpe) && File.Exists(source))
                tryEuterpeFirst = File.GetLastWriteTimeUtc(euterpe) >= File.GetLastWriteTimeUtc(source);
        }
        catch { /* 时间戳读取失败按默认顺序 */ }

        if (tryEuterpeFirst)
        {
            var fromEuterpe = LoadMdRatingsFromEuterpeTable(euterpe);
            if (fromEuterpe != null) return fromEuterpe;
            var fromSource = LoadMdRatingsFromSource(source);
            if (fromSource != null) return fromSource;
        }
        else
        {
            var fromSource = LoadMdRatingsFromSource(source);
            if (fromSource != null) return fromSource;
            var fromEuterpe = LoadMdRatingsFromEuterpeTable(euterpe);
            if (fromEuterpe != null) return fromEuterpe;
        }
        return LoadCacheFile("md.json");
    }

    /// <summary>Euterpe vanilla-table.json → 定数表;文件不存在/不可用返回 null(交给下一来源)。</summary>
    private static Dictionary<string, float>? LoadMdRatingsFromEuterpeTable(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("constants", out var constants) ||
                constants.ValueKind != JsonValueKind.Object)
            {
                MelonLogger.Warning("[BetterSort] Euterpe vanilla-table.json 缺 constants,回退其他 md 定数来源");
                return null;
            }
            var stamp = doc.RootElement.TryGetProperty("stamp", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString() : "?";
            var songs = constants.EnumerateObject().Count();
            var result = ParseMdRatingArrays(constants);
            if (result.Count == 0)
            {
                MelonLogger.Warning("[BetterSort] Euterpe vanilla-table.json 解析出 0 条,回退其他 md 定数来源");
                return null;
            }
            MelonLogger.Msg($"[BetterSort] md 定数取自 Euterpe vanilla-table(stamp={stamp}):{result.Count} 条(覆盖 {songs} 首)");
            return result;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] Euterpe vanilla-table.json 解析失败:{ex.Message},回退其他 md 定数来源");
            return null;
        }
    }

    /// <summary>md-source.json(裸 uid→数组映射)→ 定数表;不可用返回 null。</summary>
    private static Dictionary<string, float>? LoadMdRatingsFromSource(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var result = ParseMdRatingArrays(doc.RootElement);
            // v0.6.33(审查 P2):可解析但解析结果为空({} / 全是非数组成员)的
            // md-source.json 不能遮蔽 md.json——否则用户拖进来一份空文件会让
            // 已有 md 定数静默失效。空结果回退 md.json 并给出诊断。
            if (result.Count > 0)
            {
                MelonLogger.Msg($"[BetterSort] md-source.json 解析:{result.Count} 条");
                return result;
            }
            MelonLogger.Warning("[BetterSort] md-source.json 可解析但 0 条,回退 md.json");
            return null;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] md-source.json 解析失败:{ex.Message},回退 md.json");
            return null;
        }
    }

    /// <summary>uid → ["萌新","高手","大触","隐藏","弹幕"] 数组映射的公共解析(两种来源同构)。</summary>
    private static Dictionary<string, float> ParseMdRatingArrays(JsonElement constants)
    {
        var result = new Dictionary<string, float>();
        foreach (var song in constants.EnumerateObject())
        {
            var arr = song.Value;
            if (arr.ValueKind != JsonValueKind.Array) continue;
            var i = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (i > (int)DifficultyBucket.Danmaku) break;
                var v = item.ValueKind == JsonValueKind.Number ? item.GetSingle()
                      : item.ValueKind == JsonValueKind.String && float.TryParse(item.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p
                      : 0f;
                if (v > 0f) result[$"{song.Name}-{i}"] = v;
                i++;
            }
        }
        return result;
    }

    private static void TryQuarantineCorruptCache(string path)
    {
        try
        {
            var corrupt = path + ".corrupt";
            if (File.Exists(corrupt)) File.Delete(corrupt);
            File.Move(path, corrupt);
        }
        catch { /* 兜底失败也不致命 */ }
    }

    private static void SaveCacheFileAtomic(string name, Dictionary<string, float> ratings)
    {
        var path = Path.Combine(CacheDir, name);
        var cache = new CacheFile { UpdatedAt = DateTime.UtcNow, Ratings = ratings };
        var json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });

        // 写到临时文件后 File.Replace 原子重命名,避免游戏退出时
        // 半写 JSON 把下次启动的 LoadCacheFile 反序列化彻底失败。
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, json, Encoding.UTF8);
            if (File.Exists(path))
            {
                File.Replace(tmp, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] {name} 写入失败:{ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    // ===================== moe 定数:musedash.moe API =====================
    // GET https://api.musedash.moe/diffdiff
    // Response: [["uid", difficulty, level, absolute, relative], ...]
    // difficulty 是 0 基(0=萌新 1=高手 2=大触 3=隐藏 4=弹幕),与 BetterSort 内部
    // DifficultyBucket 一致;注意游戏日志里的 music_difficulty 是 1 基,两者差 1。
    // 缓存键 "{musicUid}-{bucketIndex}"(musicUid 是 "{专辑序号}-{歌序号}",不含难度)。

    private static async Task<Dictionary<string, float>?> FetchMoeRatingsAsync()
    {
        try
        {
            var json = await _http.GetStringAsync("https://api.musedash.moe/diffdiff");
            return ParseMoeDiffJson(json);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] moe 定数拉取失败:{ex.Message}");
            return null;
        }
    }

    private static Dictionary<string, float> ParseMoeDiffJson(string json)
    {
        // 2D 数组
        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json);
        if (rows is null) return new Dictionary<string, float>();

        var result = new Dictionary<string, float>(rows.Count);
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Array) continue;
            var arr = row.EnumerateArray().ToArray();
            if (arr.Length < 5) continue;

            // 单行容错(v0.6.28 审计修复):GetInt32/GetSingle 对异常大的数或浮点
            // 字面量会抛 FormatException——旧版一行坏数据让整批(上万条)定数更新
            // 永久失败,只有一条无症状 warning。行级跳过,其余照常导入。
            try
            {
                // arr[0] = musicUid (string), arr[1] = difficulty (int 0..4),
                // arr[2] = level (string like "12"), arr[3] = absolute, arr[4] = relative
                var musicUid = arr[0].ValueKind == JsonValueKind.String ? arr[0].GetString() : null;
                var difficulty = arr[1].ValueKind == JsonValueKind.Number ? arr[1].GetInt32() : -1;
                var relative = arr[4].ValueKind == JsonValueKind.Number ? arr[4].GetSingle() : 0f;

                if (string.IsNullOrEmpty(musicUid) || difficulty < 0) continue;
                var key = $"{musicUid}-{difficulty}";
                result[key] = relative;
            }
            catch { /* 单行解析失败跳过,不放弃整个数据集 */ }
        }

        MelonLogger.Msg($"[BetterSort] moe 定数解析:{result.Count} 条");
        return result;
    }

    // ===================== md 定数:萝卜子(未实现) =====================

    private static async Task<Dictionary<string, float>?> FetchMdRatingsAsync()
    {
        // 萝卜子 BOT 的数据目前没有公开 API。
        // 备选方案:
        //   1. 让用户手动粘贴一份表(precompute 成 md.json)
        //   2. 反编译 Euterpe-org/Euterpe 看它怎么拿的
        //   3. 等 萝卜子开放数据
        // 现阶段先返回 null(保留旧缓存)。
        await Task.Yield();
        return null;
    }
}