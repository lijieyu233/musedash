internal static class MelonLogger
{
    internal static readonly List<string> Warnings = new();
    public static void Msg(string message) { }
    public static void Warning(string message) => Warnings.Add(message);
}

namespace BetterSort
{
    internal static class SettingManager
    {
        internal static Sort.SortMode SortMode = Sort.SortMode.Achievement;
    }
}

namespace UnityEngine
{
    internal static class Time { internal static float unscaledTime; }
}

namespace Il2Cpp
{
    internal sealed class MusicTagManager
    {
        internal static MusicTagManager instance = new();
        internal FakeDatabase m_DbMusicTag = new();
    }
    internal sealed class FakeDatabase
    {
        internal List<string> m_StageShowMusicUids = new() { "played-low", "played-high", "unplayed" };
    }
}

namespace BetterSort.UI
{
    internal static class StageVisibility
    {
        internal static bool IsSongListVisible;
        internal static FakeStage Stage = new();
    }
    internal sealed class FakeStage
    {
        internal FakeScroll musicFancyScrollView = new();
        internal int Calls;
        internal int Selected = 2;
        internal void ChangeMusic(int index) { Selected = index; Calls++; }
    }
    internal sealed class FakeScroll
    {
        internal int Target = 2;
        internal void ScrollToDataIndex(int index, float duration, bool relative) { Target = index; }
    }
}

namespace BetterSort.Data
{
    internal static class ScoreRepository { internal static string? CacheDir => null; }
    internal static class ChartNotesRepository
    {
        public static bool NeedsFullSeed => false;
        public static int Count => 0;
        public static void MarkSeedResult(bool value) { }
        public static void OfferTotal(string uid, int bucket, int total) { }
    }
}
