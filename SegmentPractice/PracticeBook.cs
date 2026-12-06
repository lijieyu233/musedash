using Il2CppAssets.Scripts.Database;
using Il2CppFormulaBase;
using Il2CppGameLogic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Notes = Il2CppSystem.Collections.Generic.List<Il2CppGameLogic.MusicData>;
using NativeDecimal = Il2CppSystem.Decimal;

namespace SegmentPractice;

// A group owns one generated clip and two runtime note lists. No asset or
// selected-song record is edited. Native loading creates the timers and pool.
internal sealed class PracticeBook : IDisposable
{
    internal const int Rounds = 8;
    internal string Chart { get; }
    internal double Start { get; }
    internal double End { get; }
    internal double Period { get; }
    internal AudioClip Clip { get; }
    internal bool Applied { get; private set; }
    internal bool Entered { get; set; }
    internal string? Failure { get; set; }
    private readonly Notes notes, sorted;
    private DBStageInfo? db;
    private StageBattleComponent? host;
    private AudioSource? player;
    private Notes? originalNotes, originalSorted, originalDb;
    private AudioClip? originalClip;

    private PracticeBook(string chart, double start, double end, double period, AudioClip clip, Notes notes, Notes sorted)
    {
        Chart = chart; Start = start; End = end; Period = period; Clip = clip;
        this.notes = notes; this.sorted = sorted;
    }

    private static double Seconds(NativeDecimal time) => NativeDecimal.ToDouble(time);
    private static NativeDecimal Stamp(double seconds) => (NativeDecimal)seconds;

    internal static PracticeBook Create(string chart, SegmentRange range, StageBattleComponent stage, AudioSource player)
    {
        var clip = player.clip;
        if (clip == null || (!stage.isPause && !player.isPlaying) || clip.frequency <= 0 || clip.channels <= 0)
            throw new InvalidOperationException("请在歌曲播放或暂停时生成练习谱");
        var data = GlobalDataBase.dbStageInfo;
        if (stage.isSceneChangeType || data.sceneEvents?.Count > 0 || data.sceneDialogEvents?.Count > 0 ||
            Il2Cpp.SpecialSongManager.instance.IsSpecialMusic() ||
            Il2Cpp.SpecialSongManager.instance.IsBarrageBms(GlobalDataBase.dbBattleStage.musicUid))
            throw new InvalidOperationException("此谱含特殊玩法、场景事件或对白，目前只支持普通谱面");

        var source = stage.GetMusicData();
        if (source == null || source.Count < 2 || source[0].objId != 0)
            throw new InvalidOperationException("音符列表尚未就绪");
        double offset = stage.timeFromMusicStart - player.time;
        if (Math.Abs(offset) > 3) throw new InvalidOperationException("请等待音乐与谱面时钟对齐");
        double a = range.StartSeconds, b = range.EndSeconds;
        var holds = new List<(double Head, double Tail)>();
        for (int i = 1; i < source.Count; i++)
        {
            var n = source[i];
            if (n.isLongPressStart && n.endIndex > i && n.endIndex < source.Count)
                holds.Add((Seconds(n.tick) - offset, Seconds(source[n.endIndex].tick) - offset));
            if (n.isLongPressing || n.isLongPressEnd)
                holds.Add((Seconds(n.longPressPTick) - offset, Seconds(n.tick) - offset));
        }
        // Extending one boundary can intersect a hold on the other lane.
        double oldA, oldB;
        do
        {
            oldA = a; oldB = b;
            foreach (var (head, tail) in holds)
            {
                if (head < a && tail >= a) a = head;
                if (head <= b && tail > b) b = tail;
            }
        } while (a != oldA || b != oldB);
        if (a < -0.001 || b > clip.length) throw new InvalidOperationException("长条超出可读取的音乐范围");
        a = Math.Max(0, a);

        var ids = new List<int>();
        var index = new Dictionary<int,int>();
        double lead = range.LeadInSeconds;
        for (int i = 1; i < source.Count; i++)
        {
            var n = source[i];
            double t = Seconds(n.tick) - offset;
            if (t < a - 0.00001 || t > b + 0.00001) continue;
            if (n.objId != i || n.isBossNote) throw new InvalidOperationException("此段含 Boss 或特殊音符索引");
            index.Add(i, ids.Count + 1);
            ids.Add(i);
            lead = Math.Max(lead, a - Seconds(n.showTick) + 0.02);
        }
        if (ids.Count == 0 || ids.Count * Rounds > 8000)
            throw new InvalidOperationException("片段为空或音符过多，请调整 A/B 范围");

        int rate = clip.frequency;
        int frameA = checked((int)Math.Round(a * rate)), frameB = checked((int)Math.Round(b * rate));
        int leadFrames = checked((int)Math.Ceiling(lead * rate));
        int periodFrames = checked(leadFrames + frameB - frameA);
        int totalFrames = checked(periodFrames * Rounds + rate); // allow final judgements to finish
        if (periodFrames <= 0 || totalFrames / (double)rate > 350 ||
            (long)totalFrames * clip.channels * sizeof(float) > 128L * 1024 * 1024)
            throw new InvalidOperationException("八轮合计过长，请缩短 A/B 范围");
        var result = new Notes();
        var order = new List<(double Tick, int Index)>();
        result.Add(source[0]);
        order.Add((Seconds(source[0].tick), 0));
        for (int round = 0; round < Rounds; round++)
        {
            int first = round * ids.Count;
            double shift = (round * periodFrames + leadFrames - frameA) / (double)rate;
            int Map(int id) => id <= 0 ? id : index.TryGetValue(id, out int local)
                ? first + local : throw new InvalidOperationException("片段边缘截断了关联音符，请扩大 A/B 范围");
            foreach (int id in ids)
            {
                // The IL2CPP value-list getter boxes a copy of the struct.
                // Allocate new reference lists for all mutable index relations.
                var n = source[id];
                n.objId = checked((short)Map(id));
                n.tick = Stamp(Seconds(n.tick) + shift);
                n.showTick = Stamp(Math.Max(0, Math.Round((Seconds(n.showTick) + shift) * 100) / 100));
                var config = n.configData;
                config.time = Stamp(Seconds(config.time) + shift);
                n.configData = config;
                if (n.isLongPressing || n.isLongPressEnd)
                    n.longPressPTick = Stamp(Seconds(n.longPressPTick) + shift);
                n.endIndex = Map(n.endIndex);
                n.doubleIdx = Map(n.doubleIdx);
                var peers = n.sameTickNoteIdx;
                if (peers != null)
                {
                    var remapped = new Il2CppSystem.Collections.Generic.List<int>();
                    for (int j = 0; j < peers.Count; j++) remapped.Add(Map(peers[j]));
                    n.sameTickNoteIdx = remapped;
                }
                result.Add(n);
                order.Add((Seconds(n.tick), n.objId));
            }
        }
        var sorted = new Notes();
        foreach (var item in order.OrderBy(x => x.Tick).ThenBy(x => x.Index)) sorted.Add(result[item.Index]);
        var output = AudioClip.Create("SegmentPractice eight rounds", totalFrames, clip.channels, rate, false);
        if (output == null) throw new InvalidOperationException("无法分配练习音频");
        try
        {
            output.hideFlags = HideFlags.DontUnloadUnusedAsset;
            int from = Math.Max(0, frameA - leadFrames);
            int prefix = Math.Max(0, leadFrames - frameA);
            int frames = Math.Min(frameB, clip.samples) - from;
            if (frames <= 0) throw new InvalidOperationException("音乐片段为空");
            var samples = new Il2CppStructArray<float>(checked(frames * clip.channels));
            if (!clip.GetData(samples, from) || !samples.Any(value => value != 0f))
                throw new InvalidOperationException("这段音频无法读取或完全静音");
            for (int round = 0; round < Rounds; round++)
                if (!output.SetData(samples, round * periodFrames + prefix))
                    throw new InvalidOperationException("无法写入练习音频");
            return new(chart, a, b, periodFrames / (double)rate, output, result, sorted);
        }
        catch { UnityEngine.Object.Destroy(output); throw; }
    }

    internal void Apply(StageBattleComponent stage, AudioSource bgm)
    {
        host = stage; player = bgm; db = GlobalDataBase.dbStageInfo;
        originalNotes = stage.m_MusicTickData; originalSorted = stage.m_SortedMusicTickData;
        originalDb = db.musicList; originalClip = bgm.clip;
        try
        {
            stage.m_MusicTickData = notes;
            stage.m_SortedMusicTickData = sorted;
            db.SetRuntimeMusicData(notes);
            bgm.clip = Clip;
            Applied = true;
        }
        catch { Restore(); throw; }
    }

    private void Restore()
    {
        if (host?.m_MusicTickData?.Pointer == notes.Pointer) host.m_MusicTickData = originalNotes;
        if (host?.m_SortedMusicTickData?.Pointer == sorted.Pointer) host.m_SortedMusicTickData = originalSorted;
        if (db?.musicList?.Pointer == notes.Pointer) db.SetRuntimeMusicData(originalDb);
        if (player != null && player.clip == Clip) { player.Stop(); player.clip = originalClip; }
        Applied = false;
    }

    public void Dispose()
    {
        try { Restore(); }
        finally { if (Clip != null) UnityEngine.Object.Destroy(Clip); }
    }
}
