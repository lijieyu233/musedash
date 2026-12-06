using Il2Cpp;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// v0.6.1:右下角入口按钮已取消(按反馈,排序选项像左下角难度 chip 一样常驻竖排,
/// 见 <see cref="SortPopupMenu"/>),本类只保留两件事:
/// 1. <see cref="GetCjkFontOrDefault"/> 共享 CJK 字体(所有 UI 组件都在用);
/// 2. Hide/Show/Refresh 空实现,兼容 SelectorWindow/Main 的既有调用点。
/// </summary>
internal static class SortIndicator
{
    public static void Initialize() { }
    public static void Refresh() { }
    public static void Hide() { }
    public static void Show() { }
    /// <summary>
    /// H8 修复:Cleanup 必须清字体缓存,否则 F8 重载 mod 时:
    ///  - _cjkFontCache / _fallbackFont 静态字段仍引用旧的 UnityEngine.Font
    ///  - 该 Font 的 native 句柄在 IL2CPP 域重启时已失效
    ///  - 下次进游戏偶发字体渲染异常(动态字体图集句柄指向已释放内存)
    /// 把所有缓存字段置 null + 重置 lookup 标记,下次 Initialize 重新探测。
    /// v0.6.28 修复:本 mod 自己 Create 的动态字体要显式 Destroy——只置 null 的话,
    /// 字体加载失败走回退分支的环境里,每次场景往返都泄漏一个 Font 实例(含动态
    /// 图集内存)。MuseDashMirror 自带字体不是本 mod 创建的,只置 null 不 Destroy。
    /// </summary>
    public static void Cleanup()
    {
        if (_cjkFontCache != null && _cjkFontOwned)
        {
            try { UnityEngine.Object.Destroy(_cjkFontCache); } catch { /* 域卸载阶段可能已失效 */ }
        }
        if (_fallbackFont != null)
        {
            try { UnityEngine.Object.Destroy(_fallbackFont); } catch { }
        }
        _cjkFontCache = null;
        _cjkFontOwned = false;
        _fallbackFont = null;
        _cjkFontLookupDone = false;
    }
    internal static RectTransform? EntryButtonRt => null;

    /// <summary>
    /// 共享给其它 UI 的中文字体缓存。
    /// </summary>
    internal static Font? GetCjkFontShared()
    {
        if (_cjkFontLookupDone) return _cjkFontCache;
        _cjkFontCache = LoadCjkFont();
        _cjkFontLookupDone = true; // 失败结果也缓存:否则每行重建都重跑反射+文件探测+告警
        return _cjkFontCache;
    }

    // _cjkFontCache 是否为本 mod Create 的字体(OS 回退分支):是的话 Cleanup 要 Destroy,
    // MuseDashMirror 自带字体归 Mirror 管,只置 null
    private static bool _cjkFontOwned;

    /// <summary>
    /// 非空版字体获取:MuseDashMirror 字体加载失败且系统字体缺失时,
    /// 回退到 OS Arial(Unity 对不存在的 OS 字体会自动用内置字体渲染,不抛异常)。
    /// UI 构建路径一律用这个,避免把 null 传给 Text.font。
    /// 回退字体实例也只创建一次(每行各建一个 Font 会各自带动态图集,白耗内存)。
    /// </summary>
    internal static Font GetCjkFontOrDefault()
    {
        var f = GetCjkFontShared();
        if (f != null) return f;
        if (_fallbackFont == null) _fallbackFont = Font.CreateDynamicFontFromOSFont("Arial", 16);
        return _fallbackFont;
    }

    private static Font? _cjkFontCache;
    private static bool _cjkFontLookupDone;
    private static Font? _fallbackFont;

    private static Font? LoadCjkFont()
    {
        try
        {
            var fontsType = typeof(MuseDashMirror.UI.Fonts);
            var loadFontsMethod = fontsType.GetMethod(
                "LoadFonts",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            loadFontsMethod?.Invoke(null, null);
            var fontProp = fontsType.GetProperty(
                "SourceHanSansCnHeavyFont",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var museFont = fontProp?.GetValue(null) as Font;
            if (museFont != null)
            {
                MelonLogger.Msg("[BetterSort] 使用 MuseDashMirror 自带 CJK 字体 SourceHanSansCN-Heavy");
                return museFont;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] 加载 MuseDashMirror.Fonts 失败:{ex.Message}");
        }

        // CreateDynamicFontFromOSFont 的参数是"OS 字体族名",不是文件路径
        // (v0.6.1 排查修正:传路径永远不命中,中文全显示 □)
        string[] candidates =
        {
            "Noto Sans SC",
            "Microsoft YaHei",
            "SimHei",
            "SimSun",
        };
        foreach (var name in candidates)
        {
            try
            {
                // 族名候选按顺序尝试——CreateDynamicFontFromOSFont 对不存在的族名
                // 返回可用实例但渲染为内置字体,无法预检,直接尝试即可
                // (v0.6.13 修复:旧代码 File.Exists(name) 对族名恒 false,回退分支是死代码)
                var font = Font.CreateDynamicFontFromOSFont(name, 16);
                if (font != null)
                {
                    MelonLogger.Msg($"[BetterSort] 已加载 OS 字体族 {name}");
                    _cjkFontOwned = true; // 本 mod 创建的字体,Cleanup 负责 Destroy
                    return font;
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[BetterSort] 字体加载失败 {name}:{ex.Message}");
            }
        }

        MelonLogger.Warning("[BetterSort] 没找到 CJK 字体,中文会显示 □");
        return null;
    }
}
