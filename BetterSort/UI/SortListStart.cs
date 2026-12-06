using Il2Cpp;
using UnityEngine;

namespace BetterSort.UI;

internal static class SortListStart
{
    private static bool _pending;
    private static float _visibleAt = -1;

    internal static void Request()
    {
        _pending = SettingManager.SortMode != Sort.SortMode.Default;
        _visibleAt = -1;
    }

    internal static void Cancel() => _pending = false;

    internal static void Tick()
    {
        if (!_pending) return;
        if (!StageVisibility.IsSongListVisible) { _visibleAt = -1; return; }
        if (_visibleAt < 0) { _visibleAt = Time.unscaledTime; return; }
        if (Time.unscaledTime - _visibleAt > 10f) { _pending = false; return; }
        if (Time.unscaledTime - _visibleAt < 0.35f) return;
        try
        {
            var dbm = MusicTagManager.instance?.m_DbMusicTag;
            var uids = dbm?.m_StageShowMusicUids;
            var stage = StageVisibility.Stage;
            if (uids == null || uids.Count == 0 || stage == null) return;
            var fsv = stage.musicFancyScrollView;
            if (fsv == null) return;
            stage.ChangeMusic(0);
            fsv.ScrollToDataIndex(0, 0.05f, false);
            _pending = false;
            MelonLogger.Msg($"[BetterSort] 排序结果已定位到首项 uid={uids[0]}");
        }
        catch (Exception ex)
        {
            _pending = false;
            MelonLogger.Warning($"[BetterSort] 定位排序首项失败:{ex.Message}");
        }
    }
}
