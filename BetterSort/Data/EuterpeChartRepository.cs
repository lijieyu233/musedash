using System.Text.Json;

namespace BetterSort.Data;

/// <summary>
/// Euterpe(罗卜子生态 mod)自定义谱面成绩与定数(v0.6.36)。
/// <para>
/// 信息窗的 md 全局名次要与罗卜子/Euterpe 网站口径一致,参评集合必须包含自定义谱:
/// 网站把原版全难度 + Euterpe 自定义谱混在一个列表里按实绩排名(React key 是
/// uid-slot,谱面粒度)。数据全部来自 Euterpe 的本地文件,没装 Euterpe 时静默
/// 降级为"无自定义谱",原版部分不受影响:
/// </para>
/// <list type="bullet">
///   <item><c>UserData/Euterpe/Save.json</c> 的 <c>Highest</c>:
///         <c>album_{cid} → {档位: {Accuracy, …}}</c>,玩家自定义谱最佳成绩
///         (原版存档不收自定义谱成绩,这是唯一的本地来源)。</item>
///   <item><c>&lt;游戏根&gt;/Euterpe_Charts/Online/{cid}/manifest.epk</c>(MessagePack):
///         <c>meta.maps.map{N}.rating</c> = 该档定数。档位键与 map 编号一致
///         (实测 HECATONCHEIR 档2↔map2、档3↔map3、档4↔map4),且与内部 0 基
///         <see cref="BetterSort.Sort.DifficultyBucket"/> 同刻度(2=大触)。</item>
/// </list>
/// <para>
/// 已知边界:Euterpe 服务器可能保留本地已删谱面的成绩(本地 manifest 与 Save.json
/// 都没有),这部分条目网站算、本 mod 算不到——本地数据口径内名次与网站一致,
/// 差值只会来自这类服务器侧残留。
/// </para>
/// </summary>
internal static class EuterpeChartRepository
{
    /// <summary>一条可参评 md 排名的自定义谱成绩(Uid 形如 "album_3158")。</summary>
    internal readonly record struct CustomEntry(string Uid, int Bucket, float Rating, float Accuracy);

    /// <summary>
    /// 收集全部自定义谱成绩条目。Euterpe 文件缺失/解析失败返回空表(只打一次日志)。
    /// 在 b50 收尾帧的主线程调用,几十个小文件 + Save.json 总耗时毫秒级。
    /// </summary>
    public static List<CustomEntry> CollectEntries()
    {
        var result = new List<CustomEntry>();
        try
        {
            var savePath = Path.Combine(MelonEnvironment.UserDataDirectory, "Euterpe", "Save.json");
            if (!File.Exists(savePath)) return result;
            using var doc = JsonDocument.Parse(File.ReadAllText(savePath));
            if (!doc.RootElement.TryGetProperty("Highest", out var highest) ||
                highest.ValueKind != JsonValueKind.Object)
                return result;

            // Euterpe_Charts 在游戏根目录(UserData 的上一级),不依赖 MelonEnvironment
            // 是否暴露 GameRootDirectory
            var gameRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(MelonEnvironment.UserDataDirectory));
            var chartsRoot = gameRoot == null ? null : Path.Combine(gameRoot, "Euterpe_Charts", "Online");
            if (chartsRoot == null || !Directory.Exists(chartsRoot)) return result;
            foreach (var song in highest.EnumerateObject())
            {
                // 键形如 album_3158;解析出 cid 找 manifest
                var uid = song.Name;
                if (!uid.StartsWith("album_", StringComparison.Ordinal)) continue;
                if (song.Value.ValueKind != JsonValueKind.Object) continue;
                var cid = uid["album_".Length..];
                // Online 为主;Offline(本地导入)结构相同,顺手兜一层
                var manifestPath = Path.Combine(chartsRoot, cid, "manifest.epk");
                if (!File.Exists(manifestPath))
                    manifestPath = Path.Combine(Path.GetDirectoryName(chartsRoot)!, "Offline", cid, "manifest.epk");
                if (!File.Exists(manifestPath)) continue;
                var ratings = TryParseManifestRatings(manifestPath);
                if (ratings == null) continue;

                foreach (var slot in song.Value.EnumerateObject())
                {
                    // 档位键 "0".."4";map 编号与其一致
                    if (!int.TryParse(slot.Name, out var bucket) || bucket < 0 || bucket > 4) continue;
                    if (!ratings.TryGetValue($"map{bucket}", out var rating) || rating <= 0f) continue;
                    if (!slot.Value.TryGetProperty("Accuracy", out var accEl) ||
                        accEl.ValueKind != JsonValueKind.Number) continue;
                    var acc = accEl.GetSingle();
                    if (acc <= 0f) continue;
                    result.Add(new CustomEntry(uid, bucket, rating, acc));
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] Euterpe 自定义谱成绩读取失败(忽略,md 排名仅含原版):{ex.Message}");
        }
        return result;
    }

    /// <summary>manifest.epk → {map编号: 定数}。解析失败返回 null(单谱面容错,跳过该谱)。</summary>
    private static Dictionary<string, float>? TryParseManifestRatings(string path)
    {
        try
        {
            var root = MiniMsgPack.Decode(File.ReadAllBytes(path)) as Dictionary<string, object>;
            if (root == null) return null;
            if (root.TryGetValue("meta", out var metaObj) && metaObj is Dictionary<string, object> meta &&
                meta.TryGetValue("maps", out var mapsObj) && mapsObj is Dictionary<string, object> maps)
            {
                var result = new Dictionary<string, float>(maps.Count);
                foreach (var (mapName, mapVal) in maps)
                {
                    if (mapVal is not Dictionary<string, object> map) continue;
                    // rating 实测是字符串("11.1");防御性兼容数字字面量
                    if (!map.TryGetValue("rating", out var ratingObj)) continue;
                    var rating = ratingObj switch
                    {
                        string s when float.TryParse(s, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var v) => v,
                        long l => l,
                        double d => (float)d,
                        _ => 0f,
                    };
                    if (rating > 0f) result[mapName] = (float)rating;
                }
                return result;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 极简 MessagePack 解码器(只覆盖 Euterpe manifest.epk 用到的子集):
/// 正/负 fixint、fixmap/map16/map32、fixarray/array16/array32、fixstr/str8/16/32、
/// nil、bool、uint8/16/32/64、int8/16/32、float32/64。输出 DOM:
/// null / bool / double / long / string / List&lt;object&gt; / Dictionary&lt;string,object&gt;
/// (manifest 的键全是字符串,非字符串键按 ToString 归一)。
/// </summary>
internal static class MiniMsgPack
{
    public static object? Decode(byte[] data)
    {
        var pos = 0;
        return DecodeValue(data, ref pos);
    }

    private static object? DecodeValue(byte[] b, ref int pos)
    {
        if (pos >= b.Length) throw new EndOfStreamException();
        var c = b[pos++];
        if (c <= 0x7f) return (long)c;                       // 正 fixint
        if (c >= 0xe0) return (long)(sbyte)c;                // 负 fixint
        switch (c)
        {
            case 0xc0: return null;                          // nil
            case 0xc2: return false;                         // false
            case 0xc3: return true;                          // true
            case 0xcc: return (long)ReadByte(b, ref pos);    // uint8
            case 0xcd: return (long)ReadU16(b, ref pos);     // uint16
            case 0xce: return (long)ReadU32(b, ref pos);     // uint32
            case 0xcf: return (long)ReadU64(b, ref pos);     // uint64
            case 0xd0: return (long)(sbyte)ReadByte(b, ref pos);   // int8
            case 0xd1: return (long)ReadI16(b, ref pos);     // int16
            case 0xd2: return (long)ReadI32(b, ref pos);     // int32
            case 0xca: return ReadF32(b, ref pos);           // float32
            case 0xcb: return ReadF64(b, ref pos);           // float64
            case 0xd9: return ReadStr(b, ref pos, ReadByte(b, ref pos));   // str8
            case 0xda: return ReadStr(b, ref pos, ReadU16(b, ref pos));    // str16
            case 0xdb: return ReadStr(b, ref pos, ReadI32(b, ref pos));    // str32
            case 0xdc: return ReadArray(b, ref pos, ReadU16(b, ref pos));  // array16
            case 0xdd: return ReadArray(b, ref pos, (int)ReadU32(b, ref pos)); // array32
            case 0xde: return ReadMap(b, ref pos, ReadU16(b, ref pos));    // map16(manifest 的 meta 就是它)
            case 0xdf: return ReadMap(b, ref pos, (int)ReadU32(b, ref pos));   // map32
            default:
                if (c >= 0x80 && c <= 0x8f) return ReadMap(b, ref pos, c - 0x80);   // fixmap
                if (c >= 0x90 && c <= 0x9f) return ReadArray(b, ref pos, c - 0x90); // fixarray
                if (c >= 0xa0 && c <= 0xbf) return ReadStr(b, ref pos, c - 0xa0);   // fixstr
                throw new NotSupportedException($"msgpack code 0x{c:x2} @ {pos - 1}");
        }
    }

    private static Dictionary<string, object> ReadMap(byte[] b, ref int pos, int count)
    {
        var map = new Dictionary<string, object>(count);
        for (var i = 0; i < count; i++)
        {
            var key = DecodeValue(b, ref pos) ?? string.Empty;
            var value = DecodeValue(b, ref pos) ?? string.Empty;
            map[key.ToString() ?? string.Empty] = value;
        }
        return map;
    }

    private static List<object> ReadArray(byte[] b, ref int pos, int count)
    {
        var list = new List<object>(count);
        for (var i = 0; i < count; i++) list.Add(DecodeValue(b, ref pos) ?? string.Empty);
        return list;
    }

    private static byte ReadByte(byte[] b, ref int pos)
    {
        if (pos >= b.Length) throw new EndOfStreamException();
        return b[pos++];
    }

    private static ushort ReadU16(byte[] b, ref int pos)
    {
        var v = (ushort)((ReadByte(b, ref pos) << 8) | ReadByte(b, ref pos));
        return v;
    }

    private static uint ReadU32(byte[] b, ref int pos)
    {
        var v = ((uint)ReadByte(b, ref pos) << 24) | ((uint)ReadByte(b, ref pos) << 16) |
                ((uint)ReadByte(b, ref pos) << 8) | ReadByte(b, ref pos);
        return v;
    }

    private static ulong ReadU64(byte[] b, ref int pos)
    {
        var v = ((ulong)ReadU32(b, ref pos) << 32) | ReadU32(b, ref pos);
        return v;
    }

    private static short ReadI16(byte[] b, ref int pos) => (short)ReadU16(b, ref pos);
    private static int ReadI32(byte[] b, ref int pos) => (int)ReadU32(b, ref pos);

    private static float ReadF32(byte[] b, ref int pos) => BitConverter.Int32BitsToSingle(ReadI32(b, ref pos));

    private static double ReadF64(byte[] b, ref int pos)
    {
        var hi = (ulong)(uint)ReadI32(b, ref pos);
        var lo = (ulong)(uint)ReadI32(b, ref pos);
        return BitConverter.Int64BitsToDouble((long)((hi << 32) | lo));
    }

    private static string ReadStr(byte[] b, ref int pos, int len)
    {
        if (pos + len > b.Length) throw new EndOfStreamException();
        var s = System.Text.Encoding.UTF8.GetString(b, pos, len);
        pos += len;
        return s;
    }
}
