using BetterSort.UI;
using UnityEngine;

namespace BetterSort.UI;

/// <summary>
/// 监听 SettingManager 配置的三个热键:
///   - NextSortKeyName (默认 F8) —— 循环切换排序模式
///   - OpenWindowKeyName (默认 F9) —— 打开/关闭选歌器窗口
///   - CycleDifficultyKeyName (默认 R) —— 循环切换信息窗难度档
/// 通过 MelonEvents 的 OnUpdate 实现（不能用 Update 关键字因为 IL2CPP 不识别）。
/// </summary>
internal static class HotkeyListener
{
    private static KeyCode _nextSortKey = KeyCode.F8;
    private static KeyCode _openWindowKey = KeyCode.F9;
    private static KeyCode _cycleDifficultyKey = KeyCode.R;
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        try
        {
            ResolveKey(SettingManager.NextSortKeyName, KeyCode.F8, out _nextSortKey, nameof(SettingManager.NextSortKeyName));
            ResolveKey(SettingManager.OpenWindowKeyName, KeyCode.F9, out _openWindowKey, nameof(SettingManager.OpenWindowKeyName));
            ResolveKey(SettingManager.CycleDifficultyKeyName, KeyCode.R, out _cycleDifficultyKey, nameof(SettingManager.CycleDifficultyKeyName));
            MelonEvents.OnUpdate.Subscribe(OnUpdate);
            _initialized = true;
            MelonLogger.Msg($"[BetterSort] 热键监听已启动:循环={_nextSortKey} 窗口={_openWindowKey} 切档={_cycleDifficultyKey}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[BetterSort] HotkeyListener 初始化失败:{ex.Message}");
        }
    }

    private static void ResolveKey(string raw, KeyCode fallback, out KeyCode target, string configName)
    {
        if (!System.Enum.TryParse(raw, ignoreCase: true, out KeyCode kc))
        {
            MelonLogger.Warning($"[BetterSort] {configName}='{raw}' 解析失败,回退到 {fallback}");
            kc = fallback;
        }
        target = kc;
    }

    private static void OnUpdate()
    {
        try
        {
            if (Input.GetKeyDown(_nextSortKey))
            {
                // 选歌列表界面才响应(与 F9/R 守卫一致):打歌/主菜单里按 F8 会对上一局
                // 残留的列表做全量重排(一帧 CPU 尖峰)并改写残留顺序
                if (StageVisibility.IsSongListVisible) SettingManager.CycleSortMode();
            }
            else if (Input.GetKeyDown(_openWindowKey))
            {
                // 选歌列表界面才响应(F9 在主菜单/详情页按了没用)
                if (SelectorWindow.IsReady() && StageVisibility.IsSongListVisible) SelectorWindow.Toggle();
            }
            else if (Input.GetKeyDown(_cycleDifficultyKey))
            {
                // 切档热键:与点信息窗行为一致(轮换 5 档 + 隐藏窗)。选歌列表外不响应,
                // 避免主菜单误触让 DifficultyBar.Tick 关掉 canvas 又被 Cycle 唤醒
                if (DifficultyBar.IsReady() && StageVisibility.IsSongListVisible)
                {
                    UiSelect.Deselect();
                    DifficultyBar.Cycle();
                }
            }
        }
        catch { /* 容错：游戏退出时 Input 可能无效 */ }
    }

    public static void Cleanup()
    {
        try { MelonEvents.OnUpdate.Unsubscribe(OnUpdate); } catch { }
        _initialized = false;
    }
}