using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterSort.Data;

/// <summary>
/// musedash.moe 排名数据(v0.6.15):
/// <para>
/// 玩家 ID = 游戏日志里的 account_id(实测与 moe 站 player id 同一体系)。
/// <c>player/{id}</c> 返回该玩家全部成绩,每条含 <c>i</c> = 该曲+难度在 moe
/// 排行榜里的位次(0 基,+1 后即玩家在排行榜中的真实名次——含 999+,因为
/// moe 记录的是榜单原始序号,不受游戏界面 999 显示上限影响)。
/// </para>
/// <para>
/// 覆盖该玩家玩过的全部曲目,补上游戏本地排名缓存(只覆盖打开过排行榜的歌)
/// 的缺口。落盘缓存 <c>moe_rank.json</c>,离线可用;每次启动可选刷新。
/// </para>
/// </summary>
internal static class MoeRankRepository
{
    private static readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(1),
    };

    // key = "{uid}-{0基难度}",值 = 排名(1 基)
    private static readonly Dictionary<string, int> _ranks = new();
    private static volatile string? _playerId;
    private static bool _cacheLoaded;
    // 排名数据自上次落盘后是否变化(v0.6.17 修复 P0-2:之前用 _playerId 守卫,
    // 同一玩家名次变化永远写不到磁盘——名次 1 → 0 → 0 也算变化)
    private static bool _ranksDirty;
    // _ranks 变更序号(与 _ranksDirty 同锁置位):落盘完成后据此判断"写盘期间是否有
    // 新变更并入",有则不清 dirty,下一轮继续写——盲目清会把窗口内的新变更丢掉
    private static int _ranksVersion;
    // v0.6.22 in-flight 守卫(P1-1):用 Interlocked 替代 bool 守卫——读改写非原子时两个
    // 并发任务都看到 false,会跑两次。_refreshingFlag 1=在跑 0=空闲
    private static int _refreshingFlag;

    /// <summary>moe 玩家 ID(= 游戏账号 ID);未知为 null。volatile 让后台任务写入对主线程 Tick 立即可见。</summary>
    public static string? PlayerId
    {
        get
        {
            // H2 修复:同时刻多个 RefreshAsync 并发跑时,第二个进来的 _playerId 可能
            // 仍是 null(第一个还在 HTTP),重复拉。read 路径也走一把锁确保与
            // RefreshAsyncCore 内的 _playerId = accountId 写入有 happens-before。
            lock (_ranks) return _playerId;
        }
    }

    /// <summary>
    /// 查询某曲某难度的 moe 排名(1 基);无记录返回 false。
    /// v0.6.26:同名目标 bucket 查不到时,回退到该 uid 在 moe 上榜的任意难度的名次
    /// (moe player API 的 plays 数组只返回玩家打过的难度;BucketBucket 选定的难度
    /// 玩家可能根本未打过 → 直接 null 会让侧边栏大量显示 "—",体验差。
    /// 跨难度的名次可比性差(master 难度 #X ≠ hidden 难度 #X),所以优先同 bucket。
    /// 兜底实现是按 bucket 0→4 固定顺序取第一个命中,**没有**做"等级最接近"选择、
    /// 也**没有降权**——消费方(SortPatch.LeaderboardRankOf)直接把它当当前难度名次
    /// 展示,跨难度兜底值可能与真实难度名次有偏差,仅供"有参考"用途。
    /// </summary>
    public static bool TryGetRank(string uid, int bucket, out int rank)
    {
        rank = 0;
        if (string.IsNullOrEmpty(uid)) return false;
        lock (_ranks)
        {
            if (_ranks.TryGetValue($"{uid}-{bucket}", out rank)) return true;
            // 跨 bucket 兜底:同 uid 任一上榜难度的名次(限一个返回值)
            for (var b = 0; b <= 4; b++)
            {
                if (b == bucket) continue;
                if (_ranks.TryGetValue($"{uid}-{b}", out rank)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// moe 排名数据是否已就绪(缓存或在线任一)。v0.6.36:moe 全局名次的参评集合
    /// 用 <see cref="HasRecord"/> 与 musedash.moe 玩家页对齐;数据未就绪时调用方
    /// 应退化为不过滤(离线首启的近似)。
    /// </summary>
    public static bool HasAnyData
    {
        get { lock (_ranks) return _ranks.Count > 0; }
    }

    /// <summary>
    /// moe 站是否收录该 (uid,难度) 的成绩记录(精确键,无跨难度兜底)。
    /// v0.6.36:moe 站只索引上传到其榜单的成绩(实测本地 990 条游戏记录中 moe 只
    /// 收录 386 条——跨平台/早期记录不在榜),moe 名次若按本地全量排会普遍偏小,
    /// 与网站对不上;按收录集合过滤后即为网站口径。
    /// </summary>
    public static bool HasRecord(string uid, int bucket)
    {
        if (string.IsNullOrEmpty(uid)) return false;
        lock (_ranks) return _ranks.ContainsKey($"{uid}-{bucket}");
    }

    /// <summary>启动时读磁盘缓存(离线也能显示上次拉到的排名)。</summary>
    public static void LoadCache()
    {
        if (_cacheLoaded) return;
        _cacheLoaded = true;
        try
        {
            var path = CachePath;
            if (!File.Exists(path)) return;
            var doc = JsonSerializer.Deserialize<MoeRankCache>(File.ReadAllText(path, Encoding.UTF8));
            if (doc?.Ranks == null) return;
            // v0.6.26 修复:_playerId 与 _ranks 的写必须在同一把锁里——
            // 否则 PlayerId getter(读 _playerId)与 _ranks 读能读到不一致的快照。
            lock (_ranks)
            {
                // 换账号防护:磁盘缓存是上一个账号的排名。当前账号已知且不同时
                // 直接不载入——否则旧账号名次会以"取更靠前"并进新账号数据,
                // 还会以新账号的 PlayerId 落盘永久污染。
                var current = LogScoreParser.AccountId;
                if (!string.IsNullOrEmpty(current) && !string.IsNullOrEmpty(doc.PlayerId) && doc.PlayerId != current)
                {
                    MelonLogger.Msg($"[BetterSort] moe 排名缓存属于其他账号({doc.PlayerId[..8]}…),跳过载入");
                    return;
                }
                _playerId = doc.PlayerId;
                foreach (var (k, v) in doc.Ranks) _ranks[k] = v;
            }
            MelonLogger.Msg($"[BetterSort] moe 排名缓存:{doc.Ranks.Count} 条(player={doc.PlayerId})");
            // 缓存加载完就通知 UI 刷新(在 main 调 RefreshAsync 之前),
            // 否则开窗后信息窗要等 HTTP 完成才会显示排名。
            // 两个失效都走线程安全通道(标志位,主线程 Tick 帧首消费):
            // LoadCache 目前都在主线程,但调用方演进时不该靠约定保证线程
            Patches.SortPatch.InvalidateSongCache(); // 排名数据进入查询表,行缓存失效重建
            try { BetterSort.UI.SongInfoPanel.InvalidateFromBackground(); } catch { }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] moe 排名缓存损坏,忽略:{ex.Message}");
        }
    }

    private static string CachePath =>
        Path.Combine(MelonEnvironment.UserDataDirectory, "BetterSort", "moe_rank.json");

    /// <summary>
    /// 后台拉取 moe 玩家数据并解析每曲排名。账号 ID 未知时静默跳过(下次场景进入重试)。
    /// </summary>
    public static async System.Threading.Tasks.Task RefreshAsync()
    {
        LoadCache();
        var accountId = LogScoreParser.AccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            // 关键(v0.6.17):启动时日志里没扫到 account_id 就不再尝试——
            // 玩家后面 ScoreRepository.Refresh 拿到日志更新后,这里还在 null
            // 永远拉不到 moe 排名。改为每次进选曲场景 Main 都会调一次
            // RefreshAsync(见 Main.OnSceneWasLoaded),但若玩家在选歌器开着期间
            // 触发 ScoreRepository.Refresh 也要顺带重试
            MelonLogger.Msg("[BetterSort] moe 排名:账号 ID 未知,跳过(下次日志刷新后自动重试)");
            return;
        }
        if (Interlocked.CompareExchange(ref _refreshingFlag, 1, 0) != 0) return; // P1-1:已有任务在跑,等它完成
        try
        {
            await RefreshAsyncCore(accountId);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshingFlag, 0);
        }
    }

    private static async System.Threading.Tasks.Task RefreshAsyncCore(string accountId)
    {
        try
        {
            var json = await _http.GetStringAsync($"https://api.musedash.moe/player/{accountId}");
            using var doc = JsonDocument.Parse(json);

            string? nickname = null;
            if (doc.RootElement.TryGetProperty("user", out var user) &&
                user.TryGetProperty("nickname", out var nick) &&
                nick.ValueKind == JsonValueKind.String)
                nickname = nick.GetString();

            if (!doc.RootElement.TryGetProperty("plays", out var plays) ||
                plays.ValueKind != JsonValueKind.Array)
            {
                MelonLogger.Warning("[BetterSort] moe player 响应缺 plays,跳过");
                return;
            }

            var addedAny = false;
            lock (_ranks)
            {
                // 换账号防护:内存里还是上一个账号的排名时先清表再导入——否则旧账号
                // 更好的名次会按"取更靠前"覆盖新账号的真实名次,新账号没打过的歌
                // 直接显示旧账号名次,且合并结果会以新账号 PlayerId 落盘永久污染。
                // 只在"能确定是不同账号"时清(_playerId 为 null 说明缓存本来就没归属,保持合并)。
                if (_playerId != null && _playerId != accountId)
                {
                    MelonLogger.Msg($"[BetterSort] moe 排名:账号切换({_playerId[..8]}… → {accountId[..8]}…),清空旧账号排名");
                    _ranks.Clear();
                    _ranksDirty = true;
                    _ranksVersion++;
                }
                foreach (var p in plays.EnumerateArray())
                {
                    // 单条容错(v0.6.28 审计修复):GetInt32 对 "3.0"/"3e0" 这类浮点
                    // 字面量会抛 FormatException——旧版异常逃出 foreach 被整体 catch
                    // 吞掉,一批(可能几千条)排名全部丢弃且每次重试同样失败。
                    try
                    {
                        if (!p.TryGetProperty("uid", out var u) || u.ValueKind != JsonValueKind.String) continue;
                        if (!p.TryGetProperty("difficulty", out var d) || d.ValueKind != JsonValueKind.Number) continue;
                        if (!p.TryGetProperty("i", out var i) || i.ValueKind != JsonValueKind.Number) continue;
                        var uid = u.GetString();
                        if (string.IsNullOrEmpty(uid)) continue;
                        var diff = d.GetInt32();
                        var rank0 = i.GetInt32();
                        if (diff < 0 || diff > 4 || rank0 < 0) continue;
                        var key = $"{uid}-{diff}";
                        var rank = rank0 + 1; // 0 基 → 1 基
                        // 同曲同难度可能有多平台记录:取名次更靠前的
                        if (!_ranks.TryGetValue(key, out var existing) || rank < existing)
                        {
                            // v0.6.26 修复:existing 是 int 值类型,existing.Equals(rank)
                            // 是"相等性比较",意图应是"新值与旧值是否相同"(避免无变化写盘)——
                            // 改用 !=。TryGetValue 失败时 existing=0,与 rank 比:rank==0
                            // 是不脏(且 r0<0 已挡);rank!=0 必脏。
                            if (!_ranks.TryGetValue(key, out existing) || existing != rank)
                            {
                                _ranksDirty = true;
                                _ranksVersion++;
                            }
                            _ranks[key] = rank;
                            addedAny = true;
                        }
                    }
                    catch { /* 单条解析失败跳过,不放弃整批 */ }
                }
                // H2:_playerId 写在同一把锁里,确保 PlayerId getter 看到的值
                // 一定伴随 _ranks 已合并的状态(不会读到 null 配 已合并 ranks)。
                _playerId = accountId;
            }
            MelonLogger.Msg($"[BetterSort] moe 排名:{_ranks.Count} 条(nickname={nickname ?? "?"},新进 {(addedAny ? "是" : "否")})");
            // v0.6.28:有新排名时失效行构建缓存(线程池续延,字典引用清空是原子操作)
            if (addedAny) Patches.SortPatch.InvalidateSongCache();

            // 落盘(v0.6.17 修复):只要排名有变就写——之前用 _playerId 守卫,
            // 同一玩家名次进位永远写不到磁盘,导致进程重启后"历史退步"
            if (_ranksDirty)
            {
                int verAtSnapshot;
                Dictionary<string, int> snapshot;
                lock (_ranks)
                {
                    snapshot = new Dictionary<string, int>(_ranks);
                    verAtSnapshot = _ranksVersion;
                }
                // v0.6.33(审查 P2#8):dirty 标志只在落盘成功后清——旧版先清后写,
                // File.Replace/Move 被文件占用/杀毒打断时本轮变更已并入内存但 dirty
                // 已清,若后续名次不再变化就永远不落盘,重启回退旧值。
                try
                {
                    var cachePath = CachePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    var tmp = cachePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(new MoeRankCache
                    {
                        PlayerId = accountId,
                        Ranks = snapshot,
                    }, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                    if (File.Exists(cachePath)) File.Replace(tmp, cachePath, null);
                    else File.Move(tmp, cachePath);
                    // 版本没变(落盘期间无新变更)才清 dirty;有新变更留给下一轮继续写
                    lock (_ranks)
                    {
                        if (_ranksVersion == verAtSnapshot) _ranksDirty = false;
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[BetterSort] moe 排名写缓存失败:{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] moe 排名拉取失败(用缓存):{ex.Message}");
        }
    }

    private sealed class MoeRankCache
    {
        [JsonPropertyName("player_id")]
        public string? PlayerId { get; set; }

        [JsonPropertyName("ranks")]
        public Dictionary<string, int> Ranks { get; set; } = new();
    }
}
