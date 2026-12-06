using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterSort.Data;

/// <summary>
/// 内置的曲包元数据表,从 <c>Resources/packs.json</c> 反序列化得到。
/// 提供给定 <c>packUid</c> 查中文显示名的能力,作为在线曲包名(moe /albums)的离线兜底。
/// <para>
/// 键 = 游戏 <c>albumJsonIndex</c>,与 moe 站 ALBUM 序号一致——该序号随游戏更新递增,
/// 就是曲包的收录/上线顺序("曲包时间"排序按它排,v0.6.34 起不再用日期)。
/// v0.6.33 前本表还带 first_release 日期,但键是 Steam DLC 视角序号、与游戏索引错位,
/// 日期挂错包导致排序错乱,已废弃;v0.6.34 按 moe /albums 全量重生成(name_zh,键位对齐)。
/// 未来扩展直接改 packs.json 然后发新版。
/// </para>
/// </summary>
internal static class PackRepository
{
    private static Dictionary<int, PackEntry> _table = new();
    private static readonly object _tableLock = new();
    private static bool _loaded;
    private static bool _loadFailed;

    // 在线曲包名(moe /albums,全量且随游戏更新):优先于静态 packs.json
    private static readonly Dictionary<int, string> _webNames = new();
    private static readonly System.Net.Http.HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(1),
    };

    public sealed class PackEntry
    {
        [JsonPropertyName("name_zh")]
        public string NameZh { get; set; } = string.Empty;
    }

    /// <summary>
    /// 启动时调用一次,从嵌入资源加载。
    /// </summary>
    public static void Load()
    {
        if (_loaded || _loadFailed) return;

        try
        {
            var json = LoadEmbeddedJson("packs.json");

            // 解析为 Dictionary<string, JsonElement> 然后过滤掉 _ 开头的元数据
            using var doc = JsonDocument.Parse(json);
            var parsed = new Dictionary<int, PackEntry>();

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var key = prop.Name;
                if (key.StartsWith('_')) continue; // 跳过 _comment 之类的元数据
                if (!int.TryParse(key, out var uid)) continue;

                var entry = JsonSerializer.Deserialize<PackEntry>(prop.Value.GetRawText(),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (entry is not null) parsed[uid] = entry;
            }

            // 全部解析成功才赋值,避免半填充状态
            // _table 整体换引用,不需要锁。但保留锁便于将来在 ApplyNames / Load
            // 之间追加不变量检查。
            lock (_tableLock) { _table = parsed; }
            _loaded = true;
            Patches.SortPatch.InvalidateSongCache(); // 静态表入库,行缓存按当前数据重建
        }
        catch (Exception ex)
        {
            _loadFailed = true; // sticky:失败一次不再重试
            MelonLogger.Error($"[BetterSort] PackRepository 加载失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 给定曲包 UID 返回中文显示名。优先在线曲包表(moe /albums,覆盖全部新曲包),
    /// 没有再查静态 packs.json,都没有返回空串。
    /// </summary>
    public static string GetName(int packUid)
    {
        if (!_loaded) Load();
        string? webName;
        lock (_webNames)
        {
            webName = _webNames.TryGetValue(packUid, out var n) && !string.IsNullOrWhiteSpace(n) ? n : null;
        }
        if (webName != null) return webName;
        Dictionary<int, PackEntry> snap;
        lock (_tableLock) { snap = _table; }
        return snap.TryGetValue(packUid, out var entry) ? entry.NameZh : string.Empty;
    }

    /// <summary>
    /// 后台拉取 moe 站 /albums 的全量曲包中文名(随游戏更新,修复静态表过时:
    /// 基础包显示成 Just as Planned、新曲包显示成"曲包 44"等)。落盘缓存供离线用。
    /// </summary>
    public static async System.Threading.Tasks.Task RefreshWebNamesAsync(bool forceRefresh)
    {
        var cachePath = Path.Combine(
            MelonEnvironment.UserDataDirectory, "BetterSort", "packs_web.json");
        try
        {
            // 非强制时先读缓存(命中即用,避免每次启动都打 API)。
            // 缓存解析独立 try:坏了删掉继续走网络,不永久屏蔽在线名
            if (!forceRefresh && File.Exists(cachePath))
            {
                try
                {
                    var cached = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cachePath));
                    if (cached != null && cached.Count > 0)
                    {
                        lock (_webNames) { ApplyNames(cached); }
                        MelonLogger.Msg($"[BetterSort] 曲包名缓存:{cached.Count} 条");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[BetterSort] 曲包名缓存损坏,删除重拉:{ex.Message}");
                    try { File.Delete(cachePath); } catch { }
                }
            }

            var json = await _http.GetStringAsync("https://api.musedash.moe/albums");
            using var doc = JsonDocument.Parse(json);
            var names = new Dictionary<string, string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                // 键 = "ALBUM44";名 = ChineseS.title,缺了用 title
                if (!prop.Name.StartsWith("ALBUM", StringComparison.OrdinalIgnoreCase)) continue;
                if (!int.TryParse(prop.Name[5..], out var idx)) continue;
                string? name = null;
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (prop.Value.TryGetProperty("ChineseS", out var zh) &&
                        zh.TryGetProperty("title", out var zhTitle) &&
                        zhTitle.ValueKind == JsonValueKind.String)
                        name = zhTitle.GetString();
                    if (string.IsNullOrWhiteSpace(name) &&
                        prop.Value.TryGetProperty("title", out var t) &&
                        t.ValueKind == JsonValueKind.String)
                        name = t.GetString();
                }
                if (!string.IsNullOrWhiteSpace(name)) names[idx.ToString()] = name;
            }

            if (names.Count == 0) return;
            lock (_webNames) { ApplyNames(names); }
            MelonLogger.Msg($"[BetterSort] 在线曲包名:{names.Count} 条");

            // 原子落盘,离线时下次启动直接用
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var tmp = cachePath + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(names, new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(cachePath)) File.Replace(tmp, cachePath, null);
                else File.Move(tmp, cachePath);
            }
            catch (Exception ex2)
            {
                // v0.6.33(审查 P2):写盘失败时清理 .tmp 残留,与 LogScoreParser /
                // DifficultyRepository 的原子写对齐(残留会让下次写覆盖前抛异常)
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                MelonLogger.Warning($"[BetterSort] 曲包名缓存写盘失败(内存已生效):{ex2.Message}");
            }
        }
        catch (Exception ex)
        {
            // 在线曲包名失败不影响功能:回退静态表
            MelonLogger.Warning($"[BetterSort] 在线曲包名拉取失败(用静态表):{ex.Message}");
        }
    }

    private static void ApplyNames(Dictionary<string, string> names)
    {
        var applied = false;
        foreach (var (k, v) in names)
        {
            if (int.TryParse(k, out var idx) && !string.IsNullOrWhiteSpace(v))
            {
                _webNames[idx] = v;
                applied = true;
            }
        }
        // v0.6.28:曲包名进了查询表,SongInfo.PackName 的行缓存失效重建
        // (调用方可能在线程池续延上,字典引用清空是原子操作)
        if (applied) Patches.SortPatch.InvalidateSongCache();
    }

    private static string LoadEmbeddedJson(string fileName)
    {
        // 从 BetterSort.Resources.packs.json 嵌入资源读取
        var asm = typeof(PackRepository).Assembly;
        var resourceName = $"BetterSort.Resources.{fileName}";
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"嵌入资源 {resourceName} 找不到");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}