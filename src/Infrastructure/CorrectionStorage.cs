using Microsoft.Data.Sqlite;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Infrastructure;

public sealed partial class MemoryRepository
{
    private List<CorrectionCandidate> ReadCorrections(SqliteConnection c,string project)
    {
        using var query=Command(c,"SELECT c.payload,COUNT(s.segment) FROM corrections c LEFT JOIN correction_sources s ON s.candidate=c.id WHERE c.project=$p GROUP BY c.id ORDER BY COUNT(s.segment) DESC,c.rowid DESC",("$p",project));
        using var reader=query.ExecuteReader();var rows=new List<CorrectionCandidate>();
        while(reader.Read())rows.Add(Unpack<CorrectionCandidate>((byte[])reader[0]) with{Count=reader.GetInt32(1)});
        return rows;
    }
    public Task<List<CorrectionCandidate>> CorrectionsAsync(string project)=>Task.Run(()=>
    {
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);
        var rows=ReadCorrections(c,project);var terms=ReadTerms(c).ToDictionary(t=>t.Id);
        var decisions=ReadAllCorrectionDecisions(c);
        var status=AnalyzeCorrectionDecisions(decisions,terms,project);
        return rows.Select(d=>d with{ReplacementValid=status[d.Id].Valid,ReplacementReason=status[d.Id].Reason}).ToList();
    });
    public Task<List<CorrectionEvidence>> CorrectionEvidenceAsync(string id)=>Task.Run(()=>
    {
        using var c=Open();using var query=Command(c,"SELECT payload FROM correction_sources WHERE candidate=$id ORDER BY created DESC LIMIT 30",("$id",id));
        using var reader=query.ExecuteReader();var list=new List<CorrectionEvidence>();while(reader.Read())list.Add(Unpack<CorrectionEvidence>((byte[])reader[0]));return list;
    });
    private CorrectionCandidate ReadCorrection(SqliteConnection c,string id)
    {
        using var query=Command(c,"SELECT payload FROM corrections WHERE id=$id",("$id",id));
        return query.ExecuteScalar() is byte[] bytes?Unpack<CorrectionCandidate>(bytes):throw new InvalidOperationException("该纠错候选已失效，请刷新列表。");
    }
    private void SaveCorrection(SqliteConnection c,CorrectionCandidate value)
    {
        // Undo needs the user's vocabulary settings, not another copy of the
        // source quotes or the model's suspected heard form and explanations.
        if (value.PriorTerm is { } prior)
            value = value with { PriorTerm = prior.WithoutPrediction() with { Evidence = [] } };
        using var command=Command(c,"INSERT INTO corrections(id,project,revision,payload) VALUES($id,$p,$r,$b) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload",("$id",value.Id),("$p",value.ProjectId),("$r",value.Revision),("$b",Pack(value)));
        command.ExecuteNonQuery();
    }
    private static void PruneCorrections(SqliteConnection c)
    {
        // An ignored pair is an explicit preference. Confirmed terms are independently managed vocabulary.
        using var command=Command(c,"DELETE FROM corrections WHERE id NOT IN(SELECT candidate FROM correction_sources) AND id NOT IN(SELECT id FROM correction_decisions)");command.ExecuteNonQuery();
    }
    private static void MarkCorrectionDecision(SqliteConnection c,string id,bool decided)
    {
        using var command=Command(c,decided?"INSERT OR IGNORE INTO correction_decisions(id) VALUES($id)":"DELETE FROM correction_decisions WHERE id=$id",("$id",id));command.ExecuteNonQuery();
    }
    private static void RemoveCorrectionSession(SqliteConnection c,string sessionId)
    {
        using(var command=Command(c,"DELETE FROM correction_sources WHERE session=$id",("$id",sessionId)))command.ExecuteNonQuery();PruneCorrections(c);
    }
    private void SyncCorrections(SqliteConnection c,SessionData incoming,SegmentData segment,bool collect)
    {
        using(var clear=Command(c,"DELETE FROM correction_sources WHERE segment=$id",("$id",segment.Id)))clear.ExecuteNonQuery();
        using var permission=Command(c,"SELECT payload FROM sessions WHERE id=$id",("$id",incoming.Id));
        var session=permission.ExecuteScalar() is byte[] bytes?Unpack<SessionData>(bytes):null;
        if(!collect||session?.AllowLearning!=true||segment.AsrState!=AsrState.Confirmed||segment.SessionId!=session.Id)
        {PruneCorrections(c);return;}
        var existing=ReadCorrections(c,session.ProjectId);
        foreach(var change in CorrectionRules.Active(segment))
        {
            if(!CorrectionRules.ValidPair(change.Original,change.Corrected)||!Lexicon.ContainsTerm(segment.FinalText,change.Corrected))continue;
            var candidate=existing.FirstOrDefault(x=>CorrectionRules.SamePair(x,change));
            if(candidate==null)
            {
                if(existing.Count>=5000)continue;
                candidate=new(){ProjectId=session.ProjectId,Original=change.Original,Corrected=change.Corrected};
                SaveCorrection(c,candidate);existing.Add(candidate);
            }
            string after=change.AfterContext;
            var evidence=new CorrectionEvidence(session.Id,segment.Id,segment.SourceRevision,segment.EditRevision,change.BeforeContext,after,change.At);
            using var insert=Command(c,"INSERT OR REPLACE INTO correction_sources(candidate,segment,session,created,payload) VALUES($c,$s,$session,$at,$b)",("$c",candidate.Id),("$s",segment.Id),("$session",session.Id),("$at",change.At.ToUniversalTime().ToString("O")),("$b",Pack(evidence)));insert.ExecuteNonQuery();
        }
        PruneCorrections(c);
    }
    private List<CorrectionEvidence> LiveCorrectionEvidence(SqliteConnection c,CorrectionCandidate candidate)
    {
        using var query=Command(c,"SELECT e.payload,s.payload,p.payload FROM correction_sources e JOIN sessions s ON s.id=e.session JOIN segments p ON p.id=e.segment WHERE e.candidate=$id",("$id",candidate.Id));
        using var reader=query.ExecuteReader();var result=new List<CorrectionEvidence>();
        while(reader.Read())
        {
            var evidence=Unpack<CorrectionEvidence>((byte[])reader[0]);var session=Unpack<SessionData>((byte[])reader[1]);var segment=Unpack<SegmentData>((byte[])reader[2]);
            if(session.AllowLearning&&session.ProjectId==candidate.ProjectId&&segment.AsrState==AsrState.Confirmed&&segment.OutputState==OutputState.Published&&segment.EditRevision==evidence.EditRevision&&segment.SourceRevision==evidence.SourceRevision
                &&CorrectionRules.Active(segment).Any(change=>CorrectionRules.SamePair(candidate,change)))result.Add(evidence);
        }
        return result;
    }
    public async Task<TermData> ConfirmCorrectionAsync(string id,string project,CorrectionApproval approval,bool learnUsage=true)
    {
        TermData? result=null;
        await WriteAsync(c=>
        {
            using var tx=c.BeginTransaction();var candidate=ReadCorrection(c,id);
            if(candidate.ProjectId!=project||Dead(c,"project",project))throw new InvalidOperationException("项目已变化，请重新打开纠错候选。");
            if(candidate.State!=CorrectionState.Pending)throw new InvalidOperationException("请先选择待确认的候选；已忽略项可以恢复候选。");
            var sources=LiveCorrectionEvidence(c,candidate);if(sources.Count==0)throw new InvalidOperationException("纠错来源已撤销、删除或关闭学习许可。");
            if(approval.Scope!="*"&&approval.Scope!=project)throw new ArgumentException("词条范围无效。");
            string word=TermGenerationRules.Normalize(approval.Text);string alias=approval.Original.Trim();
            // Pinned is reserved strictly for user-pinned core vocabulary so confirmed corrections never starve L0 hotword slots.
            var requested=new TermData{Scope=approval.Scope,Text=word,Alias=alias,Category=approval.Category.Trim(),Weight=approval.Weight,Origin="CorrectionLearning",Pinned=false,Protect=true};requested.Validate();
            if(alias.Any(char.IsControl))throw new ArgumentException("旧写法不能包含控制字符。");
            var existing=ReadTerms(c,requested.Scope);var old=existing.FirstOrDefault(t=>SameWord(t,requested));
            if(old?.State==TermState.Disabled)throw new InvalidOperationException("词库中已有禁用的同名词条。请先在词库中启用，再确认学习。");
            if(old==null)
            {
                if(existing.Count>=CompiledLexicon.MaxScopeTerms)
                    existing=EvictScopeOverflow(c,requested.Scope,DateTimeOffset.UtcNow,incomingManualCount:1);
                if(existing.Count>=CompiledLexicon.MaxScopeTerms)
                    throw new InvalidOperationException($"此范围达到 {CompiledLexicon.MaxScopeTerms} 个词条上限。");
            }
            // Each decision owns its confirmed alias. The shared vocabulary entry carries only
            // a legacy display alias; adding another pronunciation never replaces an older rule.
            var related=old==null?[]:ReadAllCorrectionDecisions(c).Where(d=>d.State==CorrectionState.Learned&&d.TermId==old.Id).ToArray();
            var baseline=CorrectionBaseline(old,related);
            result=old==null?requested:old with{Text=word,Alias=old.Alias.Length==0?alias:old.Alias,Origin=old.Origin is "Extracted" or "Predicted" or "AutoTrial"?"CorrectionLearning":old.Origin,State=TermState.Enabled,Weight=Math.Max(old.Weight,requested.Weight),Pinned=old.Pinned,Protect=true,Revision=old.Revision+1,UpdatedAt=DateTimeOffset.UtcNow};
            SaveTerm(c,result);
            // Sibling mapping changes are not a manual edit of the vocabulary. Keep their
            // rollback watermark current while retaining guards against actual later user edits.
            foreach(var decision in baseline.Owners)
                SaveCorrection(c,decision with{PriorTerm=baseline.Prior,AppliedTermRevision=result.Revision,Revision=decision.Revision+1});
            SaveCorrection(c,candidate with{State=CorrectionState.Learned,Revision=candidate.Revision+1,LearnedText=word,LearnedScope=approval.Scope,LearnedAlias=alias,AutomaticReplacement=approval.AutomaticReplacement,TermId=result.Id,AppliedTermRevision=result.Revision,PriorTerm=baseline.Prior});
            MarkCorrectionDecision(c,id,true);
            foreach(var source in learnUsage?sources:[])
            {
                using var sample=Command(c,"SELECT s.payload,p.payload FROM sessions s JOIN segments p ON p.session=s.id WHERE s.id=$s AND p.id=$p",("$s",source.SessionId),("$p",source.SegmentId));
                SessionData? session=null;SegmentData? segment=null;
                using(var reader=sample.ExecuteReader())if(reader.Read()){session=Unpack<SessionData>((byte[])reader[0]);segment=Unpack<SegmentData>((byte[])reader[1]);}
                if(session!=null&&segment!=null)SyncTermObservations(c,session,segment,true);
            }
            tx.Commit();
        });
        return result!;
    }
    public Task<List<TermData>> ActiveCorrectionTermsAsync(string project)=>Task.Run(()=>
    {
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);
        // Payloads are encrypted; resolve ids from the decrypted decisions, never from imported aliases.
        var decisions=ReadAllCorrectionDecisions(c);var terms=ReadTerms(c).ToDictionary(t=>t.Id);
        var status=AnalyzeCorrectionDecisions(decisions,terms,project);
        return decisions.Where(d=>status[d.Id].Valid).Select(d=>MappingTerm(d,terms[d.TermId!]))
            .DistinctBy(t=>(t.Id,t.Alias,t.Text)).ToList();
    });
    private static TermData MappingTerm(CorrectionCandidate decision,TermData term)=>term with{Alias=decision.LearnedAlias};
    private static Dictionary<string,(bool Valid,string Reason)> AnalyzeCorrectionDecisions(IReadOnlyList<CorrectionCandidate> decisions,IReadOnlyDictionary<string,TermData> terms,string project)
    {
        var result=new Dictionary<string,(bool Valid,string Reason)>();
        var approved=new List<(CorrectionCandidate Decision,TermData Mapping)>();
        foreach(var decision in decisions)
        {
            string reason=decision.State!=CorrectionState.Learned?"尚未确认学习":!decision.AutomaticReplacement?"自动纠正已关闭"
                :decision.TermId==null||!terms.TryGetValue(decision.TermId,out var term)?"对应词条已删除"
                :term.State!=TermState.Enabled?"对应词条未启用"
                :term.Scope!=decision.LearnedScope||term.Text!=decision.LearnedText?"标准词或适用范围已修改，需要重新确认"
                :term.Scope!="*"&&term.Scope!=project?"不适用于当前项目"
                :decision.LearnedAlias.Length==0?"旧版记录尚未单独确认自动纠正写法":"";
            if(reason.Length>0){result[decision.Id]=(false,reason);continue;}
            approved.Add((decision,MappingTerm(decision,terms[decision.TermId!])));
        }
        var analysis=ConfirmedCorrections.AnalyzeMappings(approved.Select(p=>p.Mapping).ToArray(),project);
        for(int i=0;i<approved.Count;i++)result[approved[i].Decision.Id]=(analysis[i].Applicable,analysis[i].Reason);
        return result;
    }
    private List<CorrectionCandidate> ReadAllCorrectionDecisions(SqliteConnection c)
    {
        using var command=Command(c,"SELECT payload FROM corrections");using var reader=command.ExecuteReader();var list=new List<CorrectionCandidate>();
        while(reader.Read())list.Add(Unpack<CorrectionCandidate>((byte[])reader[0]));return list;
    }
    private static (TermData? Prior,List<CorrectionCandidate> Owners) CorrectionBaseline(TermData? current,IReadOnlyList<CorrectionCandidate> decisions)
    {
        // Old versions stored a stack of single-alias changes. Follow only an unbroken
        // revision chain, so migrating that stack cannot jump over a user's manual edit.
        var owners=new List<CorrectionCandidate>();var cursor=current;
        while(cursor!=null)
        {
            var matching=decisions.Where(d=>d.AppliedTermRevision==cursor.Revision&&!owners.Any(o=>o.Id==d.Id)).OrderBy(d=>d.Id,StringComparer.Ordinal).ToArray();
            if(matching.Length==0)break;
            var prior=matching[0].PriorTerm;
            if(prior!=null&&prior.Revision>=cursor.Revision)break;
            owners.AddRange(matching);cursor=prior;
        }
        return(cursor,owners);
    }
    public Task SetAutomaticCorrectionAsync(string id,string project,bool enabled)=>WriteAsync(c=>
    {
        using var tx=c.BeginTransaction();var decision=ReadCorrection(c,id);
        if(decision.ProjectId!=project||decision.State!=CorrectionState.Learned)throw new InvalidOperationException("请选择本项目已学习的纠错记录。");
        using var query=Command(c,"SELECT payload FROM terms WHERE id=$id",("$id",decision.TermId));
        var term=query.ExecuteScalar() is byte[] bytes?Unpack<TermData>(bytes):throw new InvalidOperationException("对应词条已删除。");
        // Pre-1.4 decisions have no LearnedAlias. Explicitly enabling one approves that
        // candidate's original spelling, not a shared term alias overwritten by another pair.
        string alias=decision.LearnedAlias.Length>0?decision.LearnedAlias:decision.Original;
        if(enabled&&(term.State!=TermState.Enabled||term.Text!=decision.LearnedText||term.Scope!=decision.LearnedScope||alias.Length==0))throw new InvalidOperationException("词条已改变或禁用，请先重新确认标准写法。");
        SaveCorrection(c,decision with{AutomaticReplacement=enabled,LearnedAlias=alias,Revision=decision.Revision+1});tx.Commit();
    });
    public Task SetCorrectionIgnoredAsync(string id,string project,bool ignored)=>WriteAsync(c=>
    {
        using var tx=c.BeginTransaction();var value=ReadCorrection(c,id);
        if(value.ProjectId!=project||Dead(c,"project",project))throw new InvalidOperationException("纠错来源项目已变化。");
        if(value.State==CorrectionState.Learned)throw new InvalidOperationException("已学习项请使用“撤销学习”，或到词库调整。");
        if(!ignored&&LiveCorrectionEvidence(c,value).Count==0)throw new InvalidOperationException("此项已没有有效来源，可在词库中手动添加词条。");
        SaveCorrection(c,value with{State=ignored?CorrectionState.Ignored:CorrectionState.Pending,Revision=value.Revision+1});MarkCorrectionDecision(c,id,ignored);tx.Commit();
    });
    public Task RevokeCorrectionAsync(string id,string project)=>WriteAsync(c=>
    {
        using var tx=c.BeginTransaction();var value=ReadCorrection(c,id);
        if(value.ProjectId!=project||value.State!=CorrectionState.Learned)throw new InvalidOperationException("请选择本项目已学习的纠错记录。");
        using var query=Command(c,"SELECT payload FROM terms WHERE id=$id",("$id",value.TermId));
        var current=query.ExecuteScalar() is byte[] bytes?Unpack<TermData>(bytes):null;
        // Other learned aliases still own this standard word. Revoke only the selected
        // decision; the final owner performs the existing guarded vocabulary rollback.
        var related=ReadAllCorrectionDecisions(c).Where(d=>d.State==CorrectionState.Learned&&d.TermId==value.TermId).ToArray();
        bool shared=related.Any(d=>d.Id!=id);
        var baseline=CorrectionBaseline(current,related);
        foreach(var owner in baseline.Owners.Where(d=>d.Id!=id))
            SaveCorrection(c,owner with{PriorTerm=baseline.Prior,AppliedTermRevision=current!.Revision,Revision=owner.Revision+1});
        if(current!=null&&!shared)
        {
            if(current.Revision!=value.AppliedTermRevision)throw new InvalidOperationException("该词条在学习后又被修改，已保留最新设置。请到词库中手动调整或删除。");
            if(baseline.Prior!=null)SaveTerm(c,baseline.Prior.WithoutPrediction() with{Evidence=current.Evidence,Revision=current.Revision+1,UpdatedAt=DateTimeOffset.UtcNow});
            else{Tombstone(c,"term",current.Id);using var remove=Command(c,"DELETE FROM terms WHERE id=$id",("$id",current.Id));remove.ExecuteNonQuery();}
        }
        SaveCorrection(c,value with{State=CorrectionState.Ignored,Revision=value.Revision+1,TermId=null,PriorTerm=null,AppliedTermRevision=0,LearnedText="",LearnedScope=""});MarkCorrectionDecision(c,id,true);tx.Commit();
    });
    private void UnlinkCorrectionTerm(SqliteConnection c,string termId)
    {
        using var query=Command(c,"SELECT payload FROM corrections");var all=new List<CorrectionCandidate>();
        using(var reader=query.ExecuteReader())while(reader.Read())all.Add(Unpack<CorrectionCandidate>((byte[])reader[0]));
        foreach(var value in all.Where(x=>x.TermId==termId))
        {SaveCorrection(c,value with{State=CorrectionState.Ignored,Revision=value.Revision+1,TermId=null,PriorTerm=null,AppliedTermRevision=0,LearnedText="",LearnedScope=""});MarkCorrectionDecision(c,value.Id,true);}
    }

    /// <summary>
    /// Records unprivileged post-delivery anchor readback or backspace+retry observations:
    /// updates UserHabitProfile EMA counters, enters new safe corrections into L2 AutoTrial sandbox,
    /// and promotes corroborated (>= 2 distinct sessions) safe corrections to L1 Core + revocable auto-replacement.
    /// Never resurrects terms/pairs previously deleted, disabled, or ignored by the user.
    /// </summary>
    public async Task<bool> ObserveLiveAdaptiveLearningAsync(
        string project,
        string sessionId,
        string beforeText,
        string afterText,
        IReadOnlyList<CorrectionChange> changes,
        bool learnHabits,
        bool learnTerms,
        DateTimeOffset? at = null)
    {
        bool changed = false;
        var now = at ?? DateTimeOffset.UtcNow;
        await WriteAsync(c =>
        {
            if (Dead(c, "project", project) || Dead(c, "session", sessionId)) return;
            using var tx = c.BeginTransaction();
            using (var sessionCmd = Command(c, "SELECT payload FROM sessions WHERE id=$id", ("$id", sessionId)))
            {
                if (sessionCmd.ExecuteScalar() is byte[] sessionBytes)
                {
                    var savedSession = Unpack<SessionData>(sessionBytes);
                    if (!savedSession.AllowLearning || savedSession.ProjectId != project) return;
                }
            }

            if (learnHabits && beforeText != afterText)
            {
                var currentHabit = ReadHabitProfile(c, project);
                var nextHabit = currentHabit.ObserveEdit(beforeText, afterText, now);
                if (!ReferenceEquals(nextHabit, currentHabit))
                {
                    SaveHabitProfile(c, nextHabit);
                    changed = true;
                }
            }

            if (learnTerms && changes.Count > 0)
            {
                var blocked = ReadSuppressed(c, project);
                var existingTerms = ReadTerms(c, project);
                var globalTerms = project == "*" ? [] : ReadTerms(c, "*");
                var decisions = ReadAllCorrectionDecisions(c).Where(d => d.ProjectId == project).ToList();

                string segmentId = sessionId;
                using (var segCmd = Command(c, "SELECT id FROM segments WHERE session=$s ORDER BY task_order DESC,sentence DESC LIMIT 1", ("$s", sessionId)))
                {
                    if (segCmd.ExecuteScalar() is string sid && sid.Length > 0) segmentId = sid;
                }

                foreach (var item in changes)
                {
                    if (!ConfirmedCorrections.IsSafePair(item.Original, item.Corrected)) continue;
                    string word = TermGenerationRules.Normalize(item.Corrected);
                    string original = item.Original.Trim();
                    if (word.Length == 0 || original.Length == 0 || original.Any(char.IsControl)) continue;

                    // Permanent suppression guard: never auto-resurrect deleted, disabled, or ignored items.
                    if (blocked.Contains(project + "\n" + word) || blocked.Contains("*\n" + word)) continue;
                    if (existingTerms.Any(t => Lexicon.SameWord(t.Text, word) && t.State == TermState.Disabled)) continue;
                    if (globalTerms.Any(t => Lexicon.SameWord(t.Text, word) && t.State == TermState.Disabled)) continue;
                    if (decisions.Any(d => d.State == CorrectionState.Ignored && d.Original == original && (d.Corrected == word || d.LearnedText == word))) continue;

                    string rawQuote = item.AfterContext.Length > 0 ? item.AfterContext : afterText;
                    string quote = CompiledLexicon.TrimEvidenceQuote(rawQuote, word, CompiledLexicon.MaxEvidenceQuoteRunes);
                    var evidence = new TermEvidence(sessionId, segmentId, 1, 0, quote, false);

                    var old = existingTerms.FirstOrDefault(t => Lexicon.SameWord(t.Text, word));
                    if (old == null)
                    {
                        var trial = new TermData
                        {
                            Scope = project,
                            Text = word,
                            Alias = original,
                            Category = "专业术语",
                            Origin = "AutoTrial",
                            State = TermState.Enabled,
                            Weight = 2,
                            Protect = false,
                            UpdatedAt = now,
                            Evidence = [evidence]
                        };
                        try { trial.Validate(); } catch (ArgumentException) { continue; }
                        SaveTerm(c, trial);
                        existingTerms.Add(trial);
                        changed = true;
                    }
                    else if (old.Origin is "AutoTrial" or "Predicted" or "Extracted")
                    {
                        var mergedEvidence = CompiledLexicon.CapEvidence(old.Evidence.Concat([evidence]), word, trimQuotes: true);
                        int distinctSessions = mergedEvidence.Select(e => e.SessionId).Distinct(StringComparer.Ordinal).Count();
                        if (distinctSessions >= 2)
                        {
                            var promoted = old.WithoutPrediction() with
                            {
                                Origin = "AutoPromoted",
                                State = TermState.Enabled,
                                Weight = Math.Max(3, old.Weight),
                                Protect = true,
                                Alias = old.Alias.Length > 0 ? old.Alias : original,
                                Evidence = mergedEvidence,
                                Revision = old.Revision + 1,
                                UpdatedAt = now
                            };
                            SaveTerm(c, promoted);
                            existingTerms.RemoveAll(t => t.Id == promoted.Id);
                            existingTerms.Add(promoted);

                            // Activate revocable automatic replacement if unambiguous.
                            bool conflictingAlias = decisions.Any(d => d.State == CorrectionState.Learned
                                && d.LearnedAlias == original && d.LearnedText != word);
                            if (!conflictingAlias)
                            {
                                var existingDecision = decisions.FirstOrDefault(d => d.Original == original && d.Corrected == word);
                                var learnedDecision = (existingDecision ?? new CorrectionCandidate
                                {
                                    ProjectId = project,
                                    Original = original,
                                    Corrected = word
                                }) with
                                {
                                    State = CorrectionState.Learned,
                                    Revision = (existingDecision?.Revision ?? 0) + 1,
                                    LearnedText = word,
                                    LearnedScope = project,
                                    LearnedAlias = original,
                                    AutomaticReplacement = true,
                                    TermId = promoted.Id,
                                    AppliedTermRevision = promoted.Revision,
                                    PriorTerm = old.Origin == "AutoTrial" ? null : old
                                };
                                SaveCorrection(c, learnedDecision);
                                MarkCorrectionDecision(c, learnedDecision.Id, true);
                                decisions.RemoveAll(d => d.Id == learnedDecision.Id);
                                decisions.Add(learnedDecision);
                            }
                            changed = true;
                        }
                        else if (mergedEvidence.Count != old.Evidence.Count || old.UpdatedAt != now)
                        {
                            var updated = old with { Evidence = mergedEvidence, Revision = old.Revision + 1, UpdatedAt = now };
                            SaveTerm(c, updated);
                            existingTerms.RemoveAll(t => t.Id == updated.Id);
                            existingTerms.Add(updated);
                            changed = true;
                        }
                    }
                }

                if (changed) EvictScopeOverflow(c, project, now);
            }

            tx.Commit();
        });
        return changed;
    }
}
