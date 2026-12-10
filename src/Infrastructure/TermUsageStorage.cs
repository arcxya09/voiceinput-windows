using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using RealtimeTranscription.Core;

namespace RealtimeTranscription.Infrastructure;

public sealed partial class MemoryRepository
{
    private List<TermData> ReadTermsWithUsage(SqliteConnection c, string project)
    {
        var baseTerms = ReadTermsCached(c, project);
        if (project != "*") baseTerms.AddRange(ReadTermsCached(c, "*"));
        return AttachUsageStats(c, baseTerms, project);
    }

    private List<TermData> ReadScopeTermsWithUsage(SqliteConnection c, string scope)
    {
        var baseTerms = ReadTermsCached(c, scope);
        return AttachUsageStats(c, baseTerms, scope == "*" ? "default" : scope);
    }

    private static List<TermData> AttachUsageStats(SqliteConnection c, List<TermData> terms, string project)
    {
        if (terms.Count == 0) return terms;
        var stats = new Dictionary<string, (long Uses, long Corrections, double UsageScore, double CorrectionScore, DateTimeOffset? LastUsed, DateTimeOffset? LastCorrected)>(StringComparer.Ordinal);
        using (var query = Command(c, """
SELECT term,
       COUNT(DISTINCT session) uses,
       COUNT(DISTINCT CASE WHEN corrected=1 THEN session END) corrections,
       MAX(created) last_used,
       MAX(corrected_at) last_corrected
FROM term_observations
WHERE project=$p
GROUP BY term
""", ("$p", project)))
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                string id = reader.GetString(0);
                stats[id] = (
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    0,
                    0,
                    reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                    reader.IsDBNull(4) ? null : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture));
            }
        }

        using (var archive = Command(c, "SELECT term,uses,corrections,usage_score,correction_score,last_used,last_corrected FROM term_stats_archive WHERE project=$p", ("$p", project)))
        using (var reader = archive.ExecuteReader())
        {
            while (reader.Read())
            {
                string id = reader.GetString(0);
                long aUses = reader.GetInt64(1), aCorr = reader.GetInt64(2);
                double uScore = reader.GetDouble(3), cScore = reader.GetDouble(4);
                DateTimeOffset? aLastUsed = reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture);
                DateTimeOffset? aLastCorr = reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture);
                if (stats.TryGetValue(id, out var live))
                {
                    stats[id] = (
                        live.Uses + aUses,
                        live.Corrections + aCorr,
                        uScore,
                        cScore,
                        MaxDate(live.LastUsed, aLastUsed),
                        MaxDate(live.LastCorrected, aLastCorr));
                }
                else
                {
                    stats[id] = (aUses, aCorr, uScore, cScore, aLastUsed, aLastCorr);
                }
            }
        }

        var result = new List<TermData>(terms.Count);
        foreach (var t in terms)
        {
            if (stats.TryGetValue(t.Id, out var s))
            {
                result.Add(t with
                {
                    UsageCount = s.Uses,
                    CorrectionCount = s.Corrections,
                    DecayedUsageScore = s.UsageScore,
                    DecayedCorrectionScore = s.CorrectionScore,
                    LastUsedAt = s.LastUsed,
                    LastCorrectedAt = s.LastCorrected
                });
            }
            else
            {
                result.Add(t);
            }
        }
        return result;
    }

    private static DateTimeOffset? MaxDate(DateTimeOffset? a, DateTimeOffset? b) =>
        a == null ? b : b == null ? a : a >= b ? a : b;

    // Segment saves run for every confirmed sentence and retention deletes run per session;
    // decrypting the whole vocabulary each time stalls the single writer once it holds
    // hundreds of terms. Reuse a decrypted term while its stored ciphertext is unchanged:
    // every rewrite stores new bytes, so a changed term is always decrypted again.
    private readonly object termCacheSync=new();
    private readonly Dictionary<string,(byte[] Raw,TermData Term)> termCache=new(StringComparer.Ordinal);
    private void RemoveCachedTerm(string id) { lock (termCacheSync) termCache.Remove(id); }
    private void PruneTermCache(SqliteConnection c)
    {
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Command(c, "SELECT id FROM terms"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) liveIds.Add(r.GetString(0));
        lock (termCacheSync)
        {
            foreach (string key in termCache.Keys.Where(k => !liveIds.Contains(k)).ToArray())
                termCache.Remove(key);
        }
    }
    private List<TermData> ReadTermsCached(SqliteConnection c,string? scope)
    {
        using var query=Command(c,"SELECT id,payload FROM terms WHERE $s IS NULL OR scope=$s",("$s",scope));
        using var reader=query.ExecuteReader();var result=new List<TermData>();
        lock(termCacheSync)
        {
            if(termCache.Count>10000)termCache.Clear();
            while(reader.Read())
            {
                string id=reader.GetString(0);var raw=(byte[])reader[1];
                if(!termCache.TryGetValue(id,out var cached)||!cached.Raw.AsSpan().SequenceEqual(raw))termCache[id]=cached=(raw,Unpack<TermData>(raw));
                result.Add(cached.Term);
            }
        }
        return result;
    }

    private static void RemoveTermObservationSession(SqliteConnection c,string session)
    {
        using var clear=Command(c,"DELETE FROM term_observations WHERE session=$id",("$id",session));clear.ExecuteNonQuery();
    }

    private void SyncTermObservations(SqliteConnection c,SessionData incoming,SegmentData segment,bool permitted)
    {
        // Replacing the segment's observations keeps edit, undo and deletion reversible. The
        // caller performs this only after accepting its revision, in the same transaction.
        using(var clear=Command(c,"DELETE FROM term_observations WHERE segment=$id",("$id",segment.Id)))clear.ExecuteNonQuery();
        using var permission=Command(c,"SELECT payload FROM sessions WHERE id=$id",("$id",incoming.Id));
        var session=permission.ExecuteScalar() is byte[] bytes?Unpack<SessionData>(bytes):null;
        if(!permitted||session?.AllowLearning!=true||segment.SessionId!=session.Id
            ||segment.AsrState!=AsrState.Confirmed||segment.OutputState!=OutputState.Published)return;

        // Machine-generated aliases/polish must not feed their own output back as observed use.
        string content=(segment.EditRevision>0?segment.FinalText:segment.RawText).Normalize(NormalizationForm.FormC);
        var applicable=ReadTermsCached(c,session.ProjectId).Concat(session.ProjectId=="*"?[]:ReadTermsCached(c,"*"))
            .Where(t=>t.State==TermState.Enabled)
            .GroupBy(t=>TermGenerationRules.Normalize(t.Text),StringComparer.Ordinal)
            .Select(g=>g.OrderByDescending(t=>t.Scope==session.ProjectId).ThenByDescending(t=>t.UpdatedAt).ThenBy(t=>t.Id,StringComparer.Ordinal).First())
            .ToArray();
        if(applicable.Length==0)return;

        HashSet<string>? matchedIds=applicable.Length>=8?new AhoCorasickMatcher(applicable,[]).MatchObservedTermIds(content):null;
        var corrections=CorrectionRules.Active(segment).Where(x=>CorrectionRules.ValidPair(x.Original,x.Corrected)).ToArray();
        var usedAt=segment.EditRevision>0&&segment.Edits.Count>0?segment.Edits.Max(e=>e.At):session.CreatedAt;
        foreach(var term in applicable)
        {
            string normTerm=TermGenerationRules.Normalize(term.Text);
            bool hit=matchedIds!=null?matchedIds.Contains(term.Id):Lexicon.ContainsTerm(content,normTerm);
            if(!hit)continue;
            var correctedAt=corrections
                .Where(x=>x.Corrected==term.Text||(Lexicon.ContainsTerm(x.Corrected,normTerm)&&!Lexicon.ContainsTerm(x.Original,normTerm)))
                .Select(x=>(DateTimeOffset?)x.At)
                .Max();
            using var insert=Command(c,"""
INSERT INTO term_observations(term,segment,session,project,corrected,created,corrected_at)
VALUES($t,$s,$session,$p,$corrected,$at,$corrected_at)
""",("$t",term.Id),("$s",segment.Id),("$session",session.Id),("$p",session.ProjectId),
                ("$corrected",correctedAt.HasValue?1:0),("$at",usedAt.ToUniversalTime().ToString("O")),
                ("$corrected_at",correctedAt?.ToUniversalTime().ToString("O")));
            insert.ExecuteNonQuery();

            // Automatic L2 -> L1 promotion once a trial term proves useful across >= 3 distinct consenting sessions.
            if(term.Origin is "Predicted" or "AutoTrial"&&term.Scope==session.ProjectId)
            {
                using var countCmd=Command(c,"""
SELECT (SELECT COUNT(DISTINCT session) FROM term_observations WHERE term=$t AND project=$p)
     + COALESCE((SELECT uses FROM term_stats_archive WHERE term=$t AND project=$p), 0)
""",("$t",term.Id),("$p",session.ProjectId));
                long distinctSessions=Convert.ToInt64(countCmd.ExecuteScalar());
                if(distinctSessions>=CompiledLexicon.PromotionRequiredSessions)
                {
                    var promoted=term.WithoutPrediction() with
                    {
                        Origin="AutoPromoted",
                        State=TermState.Enabled,
                        Weight=Math.Max(3,term.Weight),
                        Protect=true,
                        Evidence=CompiledLexicon.CapEvidence(term.Evidence,term.Text,trimQuotes:true),
                        Revision=term.Revision+1,
                        UpdatedAt=usedAt
                    };
                    SaveTerm(c,promoted);
                }
            }
        }
    }

    public Task<int> CompactIdleAsync(string project, DateTimeOffset now, CancellationToken token = default) => WriteAsync(c =>
    {
        token.ThrowIfCancellationRequested();
        string cutoff = now.AddDays(-30).ToUniversalTime().ToString("O");
        using var tx = c.BeginTransaction();

        // Fold >30-day-old observation rows (for sessions completely older than cutoff) into term_stats_archive.
        var toFold = new List<(string Project, string Term, long Uses, long Corrections, string? LastUsed, string? LastCorrected)>();
        using (var query = Command(c, """
SELECT project, term,
       COUNT(DISTINCT session) uses,
       COUNT(DISTINCT CASE WHEN corrected=1 THEN session END) corrections,
       MAX(created) last_used,
       MAX(corrected_at) last_corrected
FROM term_observations
WHERE created < $cutoff
  AND session NOT IN (SELECT DISTINCT session FROM term_observations WHERE created >= $cutoff)
GROUP BY project, term
""", ("$cutoff", cutoff)))
        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
            {
                toFold.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
        }

        foreach (var row in toFold)
        {
            long prevUses = 0, prevCorr = 0;
            string? prevLastUsed = null, prevLastCorr = null;
            using (var existing = Command(c, "SELECT uses,corrections,last_used,last_corrected FROM term_stats_archive WHERE project=$p AND term=$t", ("$p", row.Project), ("$t", row.Term)))
            using (var r = existing.ExecuteReader())
            {
                if (r.Read())
                {
                    prevUses = r.GetInt64(0); prevCorr = r.GetInt64(1);
                    prevLastUsed = r.IsDBNull(2) ? null : r.GetString(2);
                    prevLastCorr = r.IsDBNull(3) ? null : r.GetString(3);
                }
            }
            long totalUses = prevUses + row.Uses;
            long totalCorr = prevCorr + row.Corrections;
            string? mergedLastUsed = string.CompareOrdinal(prevLastUsed, row.LastUsed) >= 0 ? prevLastUsed : row.LastUsed;
            string? mergedLastCorr = string.CompareOrdinal(prevLastCorr, row.LastCorrected) >= 0 ? prevLastCorr : row.LastCorrected;
            DateTimeOffset? lu = mergedLastUsed != null ? DateTimeOffset.Parse(mergedLastUsed, CultureInfo.InvariantCulture) : null;
            DateTimeOffset? lc = mergedLastCorr != null ? DateTimeOffset.Parse(mergedLastCorr, CultureInfo.InvariantCulture) : null;
            double uFresh = lu is { } uAt ? Math.Pow(0.5, Math.Max(0, (now - uAt).TotalDays) / 30.0) : 0;
            double cFresh = lc is { } cAt ? Math.Pow(0.5, Math.Max(0, (now - cAt).TotalDays) / 90.0) : 0;
            double uScore = totalUses > 0 ? Math.Min(24, 4 * Math.Log2(1 + (double)totalUses)) * (0.25 + 0.75 * uFresh) + 12 * uFresh : 0;
            double cScore = totalCorr > 0 ? Math.Min(12, 4 * Math.Log2(1 + (double)totalCorr)) * (0.25 + 0.75 * cFresh) + 6 * cFresh : 0;

            using var upsert = Command(c, """
INSERT INTO term_stats_archive(project,term,uses,corrections,usage_score,correction_score,last_used,last_corrected)
VALUES($p,$t,$u,$c,$us,$cs,$lu,$lc)
ON CONFLICT(project,term) DO UPDATE SET
    uses=excluded.uses,corrections=excluded.corrections,
    usage_score=excluded.usage_score,correction_score=excluded.correction_score,
    last_used=excluded.last_used,last_corrected=excluded.last_corrected
""", ("$p", row.Project), ("$t", row.Term), ("$u", totalUses), ("$c", totalCorr), ("$us", uScore), ("$cs", cScore), ("$lu", mergedLastUsed), ("$lc", mergedLastCorr));
            upsert.ExecuteNonQuery();
        }

        if (toFold.Count > 0)
        {
            using var delOld = Command(c, """
DELETE FROM term_observations
WHERE created < $cutoff
  AND session NOT IN (SELECT DISTINCT session FROM term_observations WHERE created >= $cutoff)
""", ("$cutoff", cutoff));
            delOld.ExecuteNonQuery();
        }

        EvictScopeOverflow(c, project, now);
        PruneTermCache(c);
        tx.Commit();

        using var wal = Command(c, "PRAGMA wal_checkpoint(PASSIVE)");
        wal.ExecuteNonQuery();
    }).ContinueWith(_ => 0, token);
}
