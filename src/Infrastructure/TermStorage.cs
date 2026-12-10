using Microsoft.Data.Sqlite;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Infrastructure;

public sealed partial class MemoryRepository
{
    private List<TermData> ReadTerms(SqliteConnection c, string? scope = null) => ReadTermsCached(c, scope);
    private static bool SameWord(TermData a, TermData b) => a.Scope == b.Scope && string.Equals(TermGenerationRules.Normalize(a.Text), TermGenerationRules.Normalize(b.Text), StringComparison.Ordinal);

    private List<TermData> EvictScopeOverflow(SqliteConnection c, string scope, DateTimeOffset now, int incomingManualCount = 0)
    {
        var current = ReadScopeTermsWithUsage(c, scope);
        string evalProject = scope == "*" ? "default" : scope;
        var (kept, evicted) = CompiledLexicon.EvictOverflow(current, evalProject, now, incomingManualCount);
        foreach (var stale in evicted)
        {
            Tombstone(c, "term", stale.Id);
            UnlinkCorrectionTerm(c, stale.Id);
            using var del = Command(c, "DELETE FROM terms WHERE id=$id", ("$id", stale.Id));
            del.ExecuteNonQuery();
            RemoveCachedTerm(stale.Id);
        }
        return kept;
    }

    public async Task<TermData> SaveUserTermAsync(TermData requested)
    {
        TermData? saved = null;
        await WriteAsync(c =>
        {
            using var tx = c.BeginTransaction();
            requested = requested with { Text = TermGenerationRules.Normalize(requested.Text) }; requested.Validate();
            if (!Enum.IsDefined(requested.State)) throw new ArgumentException("词条状态无效。");
            TermData? old = null;
            using (var query = Command(c, "SELECT payload FROM terms WHERE id=$id", ("$id", requested.Id)))
                if (query.ExecuteScalar() is byte[] bytes) old = Unpack<TermData>(bytes);
            var scope = ReadTerms(c, requested.Scope);
            if (scope.Any(t => t.Id != requested.Id && SameWord(t, requested))) throw new ArgumentException("此范围已存在相同词条，请编辑原词条。");
            if (!scope.Any(t => t.Id == requested.Id))
            {
                if (scope.Count >= CompiledLexicon.MaxScopeTerms)
                    scope = EvictScopeOverflow(c, requested.Scope, DateTimeOffset.UtcNow, incomingManualCount: 1);
                if (scope.Count >= CompiledLexicon.MaxScopeTerms)
                    throw new InvalidOperationException($"此范围达到 {CompiledLexicon.MaxScopeTerms} 个词条上限。");
            }
            bool renamed = old != null && old.Text != requested.Text;
            bool moved = old != null && old.Scope != requested.Scope;
            bool hadPrediction = old != null && (old.Origin is "Predicted" or "AutoTrial" || old.PredictionTopic.Length > 0);
            // The database owns provenance. A stale editor must not restore quotes
            // or a guessed spelling that were erased while the dialog was open.
            var preservedEvidence = moved || renamed && hadPrediction ? [] : old?.Evidence
                .Where(e => !renamed && hadPrediction || e.Quote.Contains(requested.Text, StringComparison.Ordinal)).ToList() ?? [];
            saved = (old ?? requested) with
            {
                Text = requested.Text, Category = requested.Category, Scope = requested.Scope, State = requested.State,
                Weight = requested.Weight, Protect = requested.Protect, Alias = requested.Alias, Pinned = requested.Pinned,
                Revision = (old?.Revision ?? 0) + 1, UpdatedAt = DateTimeOffset.UtcNow,
                Evidence = CompiledLexicon.CapEvidence(preservedEvidence, requested.Text, trimQuotes: false),
                Origin = renamed ? "UserCorrection" : old?.Origin is "Predicted" or "AutoTrial" && requested.State == TermState.Enabled ? "Manual" : old?.Origin ?? requested.Origin
            };
            if (moved || renamed || old == null) saved = saved.WithoutPrediction();
            SaveTerm(c, saved); tx.Commit();
        });
        return saved!;
    }

    public async Task<int> ImportUserTermsAsync(IReadOnlyList<TermData> input)
    {
        int added = 0;
        await WriteAsync(c =>
        {
            using var tx = c.BeginTransaction();
            foreach (var group in input.GroupBy(t => t.Scope))
            {
                var existing = ReadTerms(c, group.Key);
                var existingWords = existing.Select(t => TermGenerationRules.Normalize(t.Text)).ToHashSet(StringComparer.Ordinal);
                int incomingDistinct = group.Select(v => TermGenerationRules.Normalize(v.Text)).Where(w => !existingWords.Contains(w)).Distinct(StringComparer.Ordinal).Count();
                if (existing.Count + incomingDistinct > CompiledLexicon.MaxScopeTerms)
                {
                    existing = EvictScopeOverflow(c, group.Key, DateTimeOffset.UtcNow, incomingManualCount: incomingDistinct);
                }
                var words = existing.Select(t => TermGenerationRules.Normalize(t.Text)).ToHashSet(StringComparer.Ordinal);
                foreach (var value in group)
                {
                    var term = value.WithoutPrediction() with { Text = TermGenerationRules.Normalize(value.Text), Evidence = [] }; term.Validate();
                    if (!Enum.IsDefined(term.State)) throw new ArgumentException("词条状态无效。");
                    if (!words.Add(term.Text)) continue;
                    if (words.Count > CompiledLexicon.MaxScopeTerms) throw new ArgumentException("导入后词库超过范围上限，未写入任何词条。");
                    SaveTerm(c, term); added++;
                }
            }
            tx.Commit();
        });
        return added;
    }

    private void MergeDuplicateTerms(SqliteConnection c)
    {
        using var tx = c.BeginTransaction();
        foreach (var scope in ReadTerms(c).GroupBy(t => t.Scope))
        foreach (var group in scope.GroupBy(t => TermGenerationRules.Normalize(t.Text), StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var winner = group.OrderByDescending(t => t.Origin is "Manual" or "UserCorrection").ThenByDescending(t => t.UpdatedAt).ThenBy(t => t.Id, StringComparer.Ordinal).First();
            var merged = winner with
            {
                Revision = group.Max(t => t.Revision) + 1,
                State = group.Any(t => t.State == TermState.Disabled) ? TermState.Disabled : group.Any(t => t.State == TermState.Enabled) ? TermState.Enabled : TermState.Candidate,
                Evidence = group.SelectMany(t => t.Evidence).Where(e => winner.Origin == "Predicted" || winner.Evidence.Contains(e) && winner.PredictionTopic.Length > 0 || e.Quote.Contains(winner.Text, StringComparison.Ordinal)).DistinctBy(e => (e.SegmentId,e.SourceRevision,e.EditRevision,e.SliceStart)).ToList()
            };
            SaveTerm(c, merged);
            foreach (var duplicate in group.Where(t => t.Id != winner.Id))
            {
                Tombstone(c, "term", duplicate.Id);
                using var delete = Command(c, "DELETE FROM terms WHERE id=$id", ("$id", duplicate.Id)); delete.ExecuteNonQuery();
                RemoveCachedTerm(duplicate.Id);
            }
        }
        tx.Commit();
    }
}
