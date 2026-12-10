using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop;

public sealed partial class AppController
{
    private IReadOnlyList<TermData> approvedCorrections=[];
    private long activeTurnWindow;
    private readonly object windowContextSync = new();
    private (long WindowHandle, string ProjectId, string TailText, DateTimeOffset UpdatedAt) lastWindowContext;

    public void SetActiveTurnWindow(long windowHandle) => Volatile.Write(ref activeTurnWindow, windowHandle);

    public void RecordWindowDelivery(long windowHandle, string deliveredText, DateTimeOffset? at = null)
    {
        if (windowHandle == 0 || string.IsNullOrWhiteSpace(deliveredText)) return;
        string trimmed = deliveredText.Trim();
        string tail = JsonCodec.Count(trimmed) <= 150
            ? trimmed
            : string.Concat(trimmed.EnumerateRunes().TakeLast(150).Select(r => r.ToString()));
        lock (windowContextSync)
        {
            lastWindowContext = (windowHandle, Settings.ProjectId, tail, at ?? DateTimeOffset.UtcNow);
        }
    }

    public string GetSameWindowPreviousContext(long windowHandle, DateTimeOffset? now = null)
    {
        if (windowHandle == 0) return "";
        var at = now ?? DateTimeOffset.UtcNow;
        lock (windowContextSync)
        {
            if (lastWindowContext.WindowHandle != windowHandle
                || lastWindowContext.ProjectId != Settings.ProjectId
                || (at - lastWindowContext.UpdatedAt) > TimeSpan.FromMinutes(5))
                return "";
            return lastWindowContext.TailText;
        }
    }

    public IReadOnlyList<TermData> NextHotwords()
    {
        if (!MemoryAvailable || !Settings.UseLexicon) return [];
        var snap = lexiconSnapshot;
        var at = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref lexiconDirty) == 0
            && snap.ProjectId == Settings.ProjectId
            && ReferenceEquals(snap.DomainProfile, domainProfile)
            && snap.CompiledAt != DateTimeOffset.MinValue
            && (at - snap.CompiledAt) < TimeSpan.FromMinutes(5))
        {
            return snap.PreselectedHotwords;
        }
        return CompiledLexicon.SelectHotwords(terms, Settings, MemoryAvailable, domainProfile, at);
    }

    private int EligibleHotwords()
    {
        if (!MemoryAvailable || !Settings.UseLexicon) return 0;
        var snap = lexiconSnapshot;
        var at = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref lexiconDirty) == 0
            && snap.ProjectId == Settings.ProjectId
            && ReferenceEquals(snap.DomainProfile, domainProfile)
            && snap.CompiledAt != DateTimeOffset.MinValue
            && (at - snap.CompiledAt) < TimeSpan.FromMinutes(5))
        {
            return snap.EligibleHotwordCount;
        }
        return CompiledLexicon.EligibleTerms(terms, Settings, MemoryAvailable, domainProfile, at)
            .Select(t => Lexicon.WordKey(t.Text))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    internal bool CanObserveAdaptivePostDelivery() =>
        CanSaveMemory && Settings.AllowLearning && Settings.AdaptiveLearningEnabled;

    public async Task<bool> ObservePostDeliveryAnchorAsync(
        string sessionId,
        string deliveredText,
        string observedWindow,
        DateTimeOffset? now = null)
    {
        if (!CanObserveAdaptivePostDelivery()) return false;
        var aligned = PostDeliveryLearning.AlignAnchorWindow(deliveredText, observedWindow);
        if (aligned is not { } span) return false;
        var changes = Settings.LearnCorrections ? CorrectionRules.Detect(span.DeliveredSpan, span.EditedSpan) : [];
        await Repository.BarrierAsync();
        bool changed = await Repository.ObserveLiveAdaptiveLearningAsync(
            Settings.ProjectId,
            sessionId,
            span.DeliveredSpan,
            span.EditedSpan,
            changes,
            learnHabits: true,
            learnTerms: Settings.LearnCorrections,
            at: now);
        if (changed)
        {
            await ReloadTerms();
            LogEvent("AdaptiveAnchorObserved", turnId: sessionId, fields: [("Corrections", changes.Count)]);
        }
        return changed;
    }

    public async Task<bool> ObserveRetryUtteranceAsync(
        string retrySessionId,
        string retractedText,
        string retryText,
        DateTimeOffset? now = null)
    {
        if (!CanObserveAdaptivePostDelivery() || !Settings.LearnCorrections) return false;
        var changes = PostDeliveryLearning.CompareRetryUtterances(retractedText, retryText);
        if (changes.Count == 0) return false;
        await Repository.BarrierAsync();
        bool changed = await Repository.ObserveLiveAdaptiveLearningAsync(
            Settings.ProjectId,
            retrySessionId,
            retractedText,
            retryText,
            changes,
            learnHabits: false,
            learnTerms: true,
            at: now);
        if (changed)
        {
            await ReloadTerms();
            LogEvent("AdaptiveRetryObserved", turnId: retrySessionId, fields: [("Corrections", changes.Count)]);
        }
        return changed;
    }

    public async Task ResetHabitProfileAsync()
    {
        if (!MemoryAvailable) return;
        await knowledgeGate.WaitAsync();
        try
        {
            await Repository.ResetHabitProfileAsync(Settings.ProjectId);
            await ReloadTerms();
            await OnActor(() => Status("已重置本项目的个人排版与口头禅习惯画像。"));
        }
        finally { knowledgeGate.Release(); }
    }

    public async Task BlockHabitFillerAsync(string filler)
    {
        if (!MemoryAvailable) return;
        await knowledgeGate.WaitAsync();
        try
        {
            var updated = lexiconSnapshot.HabitProfile.BlockFiller(filler, DateTimeOffset.UtcNow);
            await Repository.SaveHabitProfileAsync(updated);
            await ReloadTerms();
            await OnActor(() => Status($"已永久屏蔽对口头起手词「{filler}」的自动清理。"));
        }
        finally { knowledgeGate.Release(); }
    }

    public async Task<string> LexiconReportAsync()
    {
        var snapshot=await SnapshotAsync();var s=snapshot.Session;
        if(s==null)return "尚无本轮语音记录。词库页可查看下一轮将选取的热词。";
        string state=s.HotwordState switch{"Sent"=>"已向 ASR 提交","Prepared"=>"已选取，尚未确认提交","Failed"=>"任务启动失败，未确认提交","Disabled"=>"本轮词库已关闭","Unavailable"=>"本地记忆不可用，本轮未使用词库",_=>"旧记录无热词快照"};
        return $"{state}：{s.Hotwords.Count} / {s.EligibleHotwordCount} 个\n本轮匹配的保护词：{s.ProtectedTermCount} 个\n已应用确认纠错：{s.AppliedCorrectionCount} 处\n"+
            (s.AppliedCorrectionTerms.Count>0?"纠正为："+string.Join("、",s.AppliedCorrectionTerms)+"\n":"")+
            "\n提交热词及实际权重（不代表云端识别准确率）：\n"+string.Join("\n",s.Hotwords.Select(t=>$"{t.Text}    {t.Weight}"));
    }
    public async Task SetAutomaticCorrectionAsync(CorrectionCandidate candidate,bool enabled)
    {
        await knowledgeGate.WaitAsync();
        try
        {
            if(Settings.ProjectId!=candidate.ProjectId)throw new InvalidOperationException("项目已切换，请重新选择记录。");
            await Repository.SetAutomaticCorrectionAsync(candidate.Id,Settings.ProjectId,enabled);await ReloadTerms();
            await OnActor(()=>{knowledgeEpoch++;Status(enabled?"已启用这组确认写法的自动纠正，下次语音输入生效。":"已关闭这组写法的自动纠正，热词仍保留。");});
        }
        finally{knowledgeGate.Release();}
    }
}
