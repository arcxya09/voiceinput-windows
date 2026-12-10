using System.Text;
using System.Text.Json;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Desktop;

public sealed partial class AppController
{
    private DomainProfile? domainProfile;
    private long lastDomainAttemptAt;
    private string? pendingDomainProject;

    // The maintenance tick retries the last burst of dictation after cooldown
    // or another dictionary job, even if no further utterance arrives.
    internal async Task RetryDeferredDomainRefreshAsync()
    {
        string? project = Interlocked.Exchange(ref pendingDomainProject, null);
        if (project != null && project == Settings.ProjectId) await RefreshDomainLexiconAsync(false);
    }

    // Check the actor's live revision as well as the saved copy. A read can
    // finish while a user's edit or loss of learning consent is still saving.
    private bool MatchesLiveDomainSource(string sessionId, string segmentId, long sourceRevision, long editRevision) =>
        engine == null || engine.Session.Id != sessionId || (engine.Session.AllowLearning &&
        engine.Segments.Any(s => s.Id == segmentId && s.AsrState == AsrState.Confirmed && s.OutputState == OutputState.Published
            && s.SourceRevision == sourceRevision && s.EditRevision == editRevision));

    private bool ProfileMatchesCurrentEdits(DomainProfile? profile) => profile == null
        || profile.Sources.All(e => MatchesLiveDomainSource(e.SessionId, e.SegmentId, e.SourceRevision, e.EditRevision));
    public string DomainReport()
    {
        var profile = domainProfile;
        if (profile == null || profile.ProjectId != Settings.ProjectId) return "尚无领域分析。启用智能领域词库后，积累历史输入即可在后台分析，也可点击立即更新。";
        var active = NextHotwords().Where(t => t.Origin == "Predicted").ToArray();
        var learned = active.Where(t => t.PredictionHeardForm.Length != 0).ToArray();
        var report = new StringBuilder($"最近分析：{profile.UpdatedAt.ToLocalTime():g}\n");
        report.AppendLine("当前项目的话题：" + string.Join("、", profile.Topics.Select(t => t.Name)));
        report.AppendLine($"下轮识别将使用 {active.Length} 个 AI 热词。其中 {learned.Length} 个来自不同听写记录中的疑似误识（权重 2–3），普通话题预测词权重保持 1。");
        foreach (var term in learned)
            report.AppendLine($"历史识别为「{term.PredictionHeardForm}」，下轮尝试「{term.Text}」（引用 {term.Evidence.Select(e => e.SessionId).Distinct().Count()} 次听写）。");
        var other = active.Where(t => t.PredictionHeardForm.Length == 0);
        if (other.Any()) report.AppendLine("其他话题热词：" + string.Join("、", other.Select(t => t.Text)));
        report.Append("模型推测只影响识别热词，历史正文和自动纠错规则保持原样。预测词超过 14 天未更新时停止使用。");
        return report.ToString();
    }

    public async Task RefreshDomainLexiconAsync(bool force = true)
    {
        if (!MemoryAvailable || !Settings.SaveMemory || !Settings.AllowLearning || !Settings.DomainLexiconEnabled)
        { if (force) throw new InvalidOperationException("请先启用本地文本记忆、允许学习和智能领域词库，并保存设置。"); return; }
        if (Keys.DeepSeekKey.Length == 0) { if (force) throw new InvalidOperationException("请先保存 DeepSeek API Key。"); return; }
        string project = Settings.ProjectId;
        long lastAttempt = Interlocked.Read(ref lastDomainAttemptAt);
        if (!force && lastAttempt != 0 && Environment.TickCount64 - lastAttempt < 120000)
        { Volatile.Write(ref pendingDomainProject, project); return; }
        if (!await extractionGate.WaitAsync(0, lifetime.Token))
        {
            if (force) throw new InvalidOperationException("另一个词库 AI 任务正在进行。");
            Volatile.Write(ref pendingDomainProject, project);
            return;
        }
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        cancelled.CancelAfter(TimeSpan.FromSeconds(40)); extraction = cancelled;
        if (force) Extracting?.Invoke(true);
        try
        {
            var snap = await SnapshotAsync();
            if (snap.State is CaptureState.Recording or CaptureState.Connecting or CaptureState.Draining || snap.Pending > 0 || snap.Unsaved > 0 || Volatile.Read(ref activePolish) > 0)
            {
                if (force) throw new InvalidOperationException("请等待当前输入和保存完成后更新领域词库。");
                Volatile.Write(ref pendingDomainProject, project);
                return;
            }
            string key = Keys.DeepSeekKey;
            long epoch = await OnActor(() => knowledgeEpoch);
            await Repository.BarrierAsync(); var samples = await Repository.DomainSamplesAsync(project, cancelled.Token);
            var prior = await Repository.DomainProfileAsync(project);
            if (!DomainLexicon.ShouldRefresh(prior, samples, DateTimeOffset.UtcNow, force))
            {
                if (force) await OnActor(() => Status("可学习历史不足 40 字，请积累一些输入后再更新。"));
                else if (prior != null && samples.Sum(s => JsonCodec.Count(s.Text)) >= 40
                    && DateTimeOffset.UtcNow - prior.UpdatedAt < TimeSpan.FromMinutes(20)
                    && prior.Fingerprint != DomainLexicon.Fingerprint(samples))
                    Volatile.Write(ref pendingDomainProject, project);
                return;
            }
            var disabled = await OnActor(() =>
            {
                if (knowledgeEpoch != epoch || Settings.ProjectId != project || !Settings.DomainLexiconEnabled
                    || !Settings.SaveMemory || !Settings.AllowLearning || samples.Any(s =>
                        !MatchesLiveDomainSource(s.Session.Id, s.Segment.Id, s.Segment.SourceRevision, s.Segment.EditRevision)))
                    throw new OperationCanceledException(cancelled.Token);
                return terms.Where(t => t.State == TermState.Disabled && (t.Scope == project || t.Scope == "*")).Select(t => t.Text)
                    .Concat(suppressed.Where(s => s.StartsWith(project + "\n", StringComparison.Ordinal) || s.StartsWith("*\n", StringComparison.Ordinal))
                        .Select(s => s.Split('\n', 2)[1])).ToArray();
            });
            object input = DomainLexicon.Input(samples, disabled);
            // Reserve against the UTF-8 model messages plus framing and maximum
            // completion, not the transport's extra JSON escapes for Chinese.
            int reserve = Encoding.UTF8.GetByteCount(DomainLexicon.Prompt) + Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(input, JsonCodec.Options))
                + 128 + DomainLexicon.MaxTokens;
            var at = DateTimeOffset.UtcNow;
            Interlocked.Exchange(ref lastDomainAttemptAt, Environment.TickCount64);
            await Repository.ReserveTermBudgetAsync(reserve, Settings.DailyExtractionTokens, at, cancelled.Token);
            UsageData? actual = null; string json;
            try { json = await deepseek.CallAsync(DomainLexicon.Prompt, input, true, DomainLexicon.MaxTokens, "domain_lexicon", key, 30000, cancelled.Token, u => actual = u); }
            finally
            {
                if (actual is { Unknown: false }) await Repository.SaveUsageAsync(new("term_budget", actual.InputTokens + actual.OutputTokens - reserve, 0, false, at));
                else if (actual == null) await Repository.SaveUsageAsync(new("term_budget", -reserve, 0, false, at));
            }
            cancelled.Token.ThrowIfCancellationRequested();
            var prediction = DomainLexicon.Parse(json, samples, project, DateTimeOffset.UtcNow);
            await knowledgeGate.WaitAsync(cancelled.Token);
            try
            {
                bool valid = await OnActor(() => knowledgeEpoch == epoch && Settings.ProjectId == project && Settings.DomainLexiconEnabled && Settings.SaveMemory && Settings.AllowLearning);
                if (!valid) throw new OperationCanceledException(cancelled.Token);
                int count = await Repository.CommitDomainPredictionAsync(samples, prediction, cancelled.Token);
                await ReloadTerms();
                if (force) await OnActor(() => Status($"领域词库已更新：{prediction.Profile.Topics.Count} 个话题，{count} 个预测易错词。下轮识别生效。"));
                LogEvent("DomainLexiconUpdated", fields: [("Topics", prediction.Profile.Topics.Count), ("Terms", count)]);
            }
            finally { knowledgeGate.Release(); }
        }
        catch (OperationCanceledException) when (!force || cancelled.IsCancellationRequested) { if (force) await OnActor(() => Status("领域分析已取消或超时，原词库保留。")); }
        catch (Exception e) when (!force) { LogEvent("DomainLexiconFailed", e); }
        finally { extraction = null; if (force) Extracting?.Invoke(false); extractionGate.Release(); }
    }
}
