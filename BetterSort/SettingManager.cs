namespace BetterSort;

/// <summary>
/// 用户可配置的设置项。MelonPreferences 持久化到
/// <c>%MuseDash%/UserData/BetterSort.cfg</c>。
/// </summary>
internal static class SettingManager
{
    private static readonly string ConfigPath =
        Path.Combine(MelonEnvironment.UserDataDirectory, $"{MelonBuildInfo.Name}.cfg");

    // 订阅的命名委托(v0.6.13 审计 HIGH 修复,0.6.28 修正实现):MelonLoader 0.6.1 的
    // MelonEvent.Subscribe 返回 void,没有 IDisposable 句柄可存——退订必须持有原委托
    // 引用调 Unsubscribe。旧版存"句柄"字段永远是 null,UnregisterSubscriptions 是死代码。
    // 委托类型是 MelonLoader 自定义的 LemonAction<,>,不是 System.Action<,>。
    private static MelonLoader.LemonAction<Sort.SortMode, Sort.SortMode>? _onSortModeEntryChanged;
    private static MelonLoader.LemonAction<bool, bool>? _onSortAscendingEntryChanged;
    private static bool _registered;

    private static MelonPreferences_Entry<Sort.SortMode> _sortMode = null!;
    private static MelonPreferences_Entry<bool> _sortAscending = null!;
    private static MelonPreferences_Entry<string> _nextSortKey = null!;
    private static MelonPreferences_Entry<string> _openWindowKey = null!;
    private static MelonPreferences_Entry<string> _cycleDifficultyKey = null!;
    private static MelonPreferences_Entry<bool> _showIndicator = null!;
    private static MelonPreferences_Entry<bool> _useFilterBucket = null!;
    private static MelonPreferences_Entry<bool> _refreshDifficultyData = null!;
    private static MelonPreferences_Entry<bool> _useSelectorWindow = null!;

    // MelonPreferences.Category 实例(用于 Save)
    private static MelonPreferences_Category _category = null!;

    // 脏标志:Value 改变后置 true,在 SaveIfDirty 中持久化。
    // 关闭了 MelonPreferences 的自动写盘,避免每次按 F8 都同步 IO。
    private static bool _dirty;

    public static Sort.SortMode SortMode => _sortMode == null ? Sort.SortMode.Default : _sortMode.Value;
    public static bool SortAscending => _sortAscending != null && _sortAscending.Value;
    // v0.6.33(审查 P2#10):全部 getter 补 null 守卫——Register 失败被 Main 吞掉后,
    // 未判空的 getter 会 NRE 冲出 OnInitializeMelon(打断后续数据层加载/后台任务),
    // 或在 UI/热键路径反复 NRE。守卫回退到各项默认值,降级只影响单个设置项。
    public static string NextSortKeyName => _nextSortKey == null ? "F8" : _nextSortKey.Value;
    public static string OpenWindowKeyName => _openWindowKey == null ? "F9" : _openWindowKey.Value;
    public static string CycleDifficultyKeyName => _cycleDifficultyKey == null ? "R" : _cycleDifficultyKey.Value;
    public static bool ShowIndicator => _showIndicator == null || _showIndicator.Value;
    public static bool UseFilterBucket => _useFilterBucket == null || _useFilterBucket.Value;
    public static bool RefreshDifficultyData => _refreshDifficultyData != null && _refreshDifficultyData.Value;
    public static bool UseSelectorWindow => _useSelectorWindow == null || _useSelectorWindow.Value;

    /// <summary>
    /// 排序模式变更时触发,UI 层订阅以即时重画角标和刷新列表。
    /// </summary>
    public static event Action<Sort.SortMode>? SortModeChanged;

    /// <summary>
    /// 升序/降序切换时触发。
    /// </summary>
    public static event Action<bool>? AscendingChanged;

    // 批量改设置时的暂存(SetSortModeAndAscending 用):值照常写入(_dirty 照常置位),
    // 事件推迟到全部写入后统一触发——分开 Set 会同帧连发两个事件,
    // SelectorWindow 的同帧去重把第二个吞掉,侧边栏会以"新模式+旧方向"重建。
    private static int _batchDepth;
    private static bool _batchSortModeChanged;
    private static bool _batchAscendingChanged;

    internal static void Register()
    {
        if (_registered) return; // 幂等守卫:重复 Register 会翻倍订阅且 _category/Entry 被覆盖
        // 旧订阅在 MelonPreferences 重建时会被 dispose,重新订阅无效——
        // 因此主事件链改为通过 Main 的静态委托字段精确 -=/+=,Register
        // 只在第一次跑时建 entry(后续 Init 跳过 Register 直接复用现有 entry)
        if (_category != null)
        {
            // entry 已存在(如 UnregisterSubscriptions 后再 Register):只重建订阅
            SubscribeEntryEvents();
            _registered = true;
            return;
        }
        try
        {
            var category = MelonPreferences.CreateCategory(MelonBuildInfo.Name, MelonBuildInfo.Name);
            category.SetFilePath(ConfigPath);
            _category = category;

            // 0.6.1 的 CreateEntry 对已存在 identifier 直接 throw "Already Exists";
            // "偏好注册表还在、本程序集静态字段已重置"的重载场景下会炸掉整个初始化。
            // 统一走 GetEntry 优先的幂等获取。
            _sortMode = GetOrCreateEntry(category, nameof(SortMode), Sort.SortMode.Default,
                "排序模式(0=默认 1=达成率 2=分数 3=mdb50 4=moeb50 5=曲包时间 6=首字母 7=BPM 8=md分数 9=moe分数)");
            _sortAscending = GetOrCreateEntry(category, nameof(SortAscending), false,
                "升序(true=升序 false=降序;首字母除外,true=A→Z)");

            _nextSortKey = GetOrCreateEntry(category, nameof(NextSortKeyName), "F8",
                "切换排序模式的热键名(UnityEngine.KeyCode 枚举名)");
            _openWindowKey = GetOrCreateEntry(category, nameof(OpenWindowKeyName), "F9",
                "打开/关闭选歌器窗口的热键名(UnityEngine.KeyCode 枚举名)");
            _cycleDifficultyKey = GetOrCreateEntry(category, nameof(CycleDifficultyKeyName), "R",
                "快速切换详细信息窗口难度档位的热键名(UnityEngine.KeyCode 枚举名)");
            _showIndicator = GetOrCreateEntry(category, nameof(ShowIndicator), true,
                "在选曲界面右下角显示当前排序状态");
            _useFilterBucket = GetOrCreateEntry(category, nameof(UseFilterBucket), true,
                "mdb50/moeb50 排序时跟随筛选锁定的难度桶(萌新/高手/大触);未锁定时默认大触");
            _refreshDifficultyData = GetOrCreateEntry(category, nameof(RefreshDifficultyData), false,
                "下次启动时重新拉取 md/moe 定数数据(强制刷新)");
            _useSelectorWindow = GetOrCreateEntry(category, nameof(UseSelectorWindow), true,
                "启用独立选歌器窗口。true=打开窗口浏览排序,点击后跳到对应曲目;" +
                "false=沿用旧行为(原地修改游戏列表)");

            SubscribeEntryEvents();
            // v0.6.33(审查 P2#10):_registered 只在全部成功后置位——旧版进门就置 true,
            // 中途抛异常(被 Main 吞掉)后永远无法重试,entry 字段留在 null,NRE 不断。
            _registered = true;
        }
        catch
        {
            // 回滚半成品订阅状态,让下次调用能干净重试(entry 已建好的会经
            // GetOrCreateEntry 复用,不会触发 "Already Exists")
            try { UnregisterSubscriptions(); } catch { }
            _category = null!;
            throw;
        }
    }

    /// <summary>把排序模式/升降序两个 entry 的事件订阅挂上(命名委托,支持精确退订)。</summary>
    private static void SubscribeEntryEvents()
    {
        // 注:此版本 MelonLoader 的 Subscribe 返回 void,无句柄可存——
        // 防翻倍靠 _registered 幂等守卫 + 命名委托 Unsubscribe(见 UnregisterSubscriptions)
        _onSortModeEntryChanged = (_, n) =>
        {
            _dirty = true;
            if (_batchDepth > 0) { _batchSortModeChanged = true; return; }
            SortModeChanged?.Invoke(n);
        };
        _sortMode.OnEntryValueChanged.Subscribe(_onSortModeEntryChanged);
        // 用反射关掉 autosave,避免每个 F8 按键都同步写 BetterSort.cfg(长按会卡 UI 线程)
        DisableAutoSave(_sortMode);

        _onSortAscendingEntryChanged = (_, n) =>
        {
            _dirty = true;
            if (_batchDepth > 0) { _batchAscendingChanged = true; return; }
            AscendingChanged?.Invoke(n);
        };
        _sortAscending.OnEntryValueChanged.Subscribe(_onSortAscendingEntryChanged);
        DisableAutoSave(_sortAscending);
    }

    /// <summary>幂等获取/创建偏好条目:已存在(重载场景)直接复用,避免 CreateEntry 抛 "Already Exists"。</summary>
    private static MelonPreferences_Entry<T> GetOrCreateEntry<T>(
        MelonPreferences_Category category, string id, T defaultValue, string description)
    {
        var existing = category.GetEntry<T>(id);
        if (existing != null) return existing;
        // MelonLoader 0.6.1 的 CreateEntry 签名(只有 identifier/defaultValue/description,
        // 没有 isHidden)。named 参数会报错,直接按位置传。
        return category.CreateEntry(id, defaultValue, description);
    }

    /// <summary>
    /// 用反射把 autosave 字段(私有 settingsAutoSave / 0.6.2+ 的公开字段)关掉。
    /// 注:已核实 0.6.1 的 Entry 上并不存在该字段——反射静默 no-op(f 为 null),
    /// 但 0.6.1 的 Value setter 本就不落盘,所以行为正确;保留调用兼容 0.6.2+。
    /// </summary>
    private static void DisableAutoSave(MelonPreferences_Entry entry)
    {
        try
        {
            var f = entry.GetType().GetField("settingsAutoSave",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            f?.SetValue(entry, false);
        }
        catch (Exception ex)
        {
            // 反射失败就保持默认行为(autosave),不致命
            MelonLogger.Warning($"[BetterSort] 关闭 BetterSort.cfg autosave 失败:{ex.Message}");
        }
    }

    /// <summary>把脏配置写盘;若无变化则跳过 IO。供 Main.OnDeinitializeMelon 调用。</summary>
    public static void SaveIfDirty()
    {
        if (!_dirty) return;
        try
        {
            _category?.SaveToFile();
            _dirty = false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 持久化 BetterSort.cfg 失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 卸载 entry 订阅(审计 HIGH 修复,0.6.28 修正实现):持有命名委托调
    /// Unsubscribe——0.6.1 的 MelonEvent.Subscribe 返回 void,旧版存的
    /// "IDisposable 句柄"永远是 null,退订实际什么都没做。幂等。
    /// </summary>
    internal static void UnregisterSubscriptions()
    {
        try
        {
            if (_onSortModeEntryChanged != null) _sortMode.OnEntryValueChanged.Unsubscribe(_onSortModeEntryChanged);
        }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] 退订排序模式事件失败:{ex.Message}"); }
        try
        {
            if (_onSortAscendingEntryChanged != null) _sortAscending.OnEntryValueChanged.Unsubscribe(_onSortAscendingEntryChanged);
        }
        catch (Exception ex) { MelonLogger.Warning($"[BetterSort] 退订升降序事件失败:{ex.Message}"); }
        _onSortModeEntryChanged = null;
        _onSortAscendingEntryChanged = null;
        _registered = false;
    }

    /// <summary>循环切换到下一个排序模式(热键 F8 触发)。</summary>
    public static void CycleSortMode()
    {
        // 注册失败(降级)时 entry 为 null:直接 return,不让 NRE 打穿热键/UI 路径
        if (_sortMode == null || _sortAscending == null) return;
        var all = Enum.GetValues<Sort.SortMode>();
        var current = SortMode;
        var next = all[(Array.IndexOf(all, current) + 1) % all.Length];
        _sortMode.Value = next; // OnEntryValueChanged 自动标 _dirty
    }

    /// <summary>直接设置排序模式(下拉 UI 点击触发)。</summary>
    public static void SetSortMode(Sort.SortMode mode)
    {
        if (_sortMode == null || _sortAscending == null) return;
        if (_sortMode.Value != mode) _sortMode.Value = mode;
    }

    /// <summary>直接切换升序/降序(下拉 UI 点击触发)。</summary>
    public static void SetAscending(bool ascending)
    {
        if (_sortMode == null || _sortAscending == null) return;
        if (_sortAscending.Value != ascending) _sortAscending.Value = ascending;
    }

    /// <summary>
    /// 一次性设置排序模式与升降序:两个值都写入后只按实际变更触发一轮事件。
    /// <para>
    /// 底部排序条点新模式专用:分开 SetSortMode+SetAscending 会同帧连发两个事件——
    /// SelectorWindow 开着时第一个事件以"新模式+旧方向"重建侧边栏,第二个被同帧去重
    /// 吞掉(显示与设置不一致);关着时游戏列表被全量重排两遍(第一遍方向还是错的)。
    /// </para>
    /// </summary>
    public static void SetSortModeAndAscending(Sort.SortMode mode, bool ascending)
    {
        if (_sortMode == null || _sortAscending == null) return;
        var modeChanged = _sortMode.Value != mode;
        var ascChanged = _sortAscending.Value != ascending;
        if (!modeChanged && !ascChanged) return;
        _batchDepth++;
        try
        {
            // 写值会触发 OnEntryValueChanged 订阅,但批内只暂存不广播
            if (modeChanged) _sortMode.Value = mode;
            if (ascChanged) _sortAscending.Value = ascending;
        }
        finally
        {
            _batchDepth--;
        }
        // 值都落定后统一通知,消费方读到的必然是最终状态
        if (_batchSortModeChanged) { _batchSortModeChanged = false; SortModeChanged?.Invoke(mode); }
        if (_batchAscendingChanged) { _batchAscendingChanged = false; AscendingChanged?.Invoke(ascending); }
    }
}