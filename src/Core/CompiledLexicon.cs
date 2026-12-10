using System.Text;

namespace RealtimeTranscription.Core;

public sealed record LexiconScanResult(
    ConfirmedCorrectionResult Corrections,
    string[] ProtectedTerms,
    string[] ObservedTermIds);

/// <summary>
/// Single-pass UTF-16 Aho-Corasick multi-pattern automaton that simultaneously resolves
/// confirmed automatic corrections, polish-protected vocabulary, and observed term hits in O(L) time.
/// </summary>
public sealed class AhoCorasickMatcher
{
    public static readonly AhoCorasickMatcher Empty = new([], []);

    private sealed class PatternEntry
    {
        public required string Pattern { get; init; }
        public string? ProtectedText { get; init; }
        public List<string> ObservedTermIds { get; } = [];
        public TermData? CorrectionMapping { get; set; }
    }

    private sealed class TrieNode
    {
        public readonly Dictionary<char, int> Next = [];
        public int Fail;
        public int[]? Outputs;
        public List<int>? OutputBuilder;
    }

    private readonly TrieNode[] nodes;
    private readonly PatternEntry[] patterns;
    private readonly bool hasCorrections;

    public int PatternCount => patterns.Length;

    public AhoCorasickMatcher(IEnumerable<TermData> scopedEnabledTerms, IEnumerable<TermData> applicableMappings)
    {
        var map = new Dictionary<string, PatternEntry>(StringComparer.Ordinal);
        PatternEntry GetOrAdd(string key)
        {
            if (!map.TryGetValue(key, out var entry))
                map[key] = entry = new PatternEntry { Pattern = key };
            return entry;
        }

        foreach (var term in scopedEnabledTerms)
        {
            if (term.State != TermState.Enabled) continue;
            string rawText = term.Text;
            if (rawText.Length > 0)
            {
                var rawEntry = GetOrAdd(rawText);
                if (term.Protect && rawEntry.ProtectedText == null)
                {
                    var updated = new PatternEntry { Pattern = rawText, ProtectedText = term.Text, CorrectionMapping = rawEntry.CorrectionMapping };
                    updated.ObservedTermIds.AddRange(rawEntry.ObservedTermIds);
                    map[rawText] = updated;
                }
            }
            string normalized = Lexicon.WordKey(term.Text);
            if (normalized.Length > 0)
            {
                var normEntry = GetOrAdd(normalized);
                if (!normEntry.ObservedTermIds.Contains(term.Id))
                    normEntry.ObservedTermIds.Add(term.Id);
            }
        }

        foreach (var mapping in applicableMappings)
        {
            if (mapping.Alias.Length == 0) continue;
            var entry = GetOrAdd(mapping.Alias);
            entry.CorrectionMapping ??= mapping;
            hasCorrections = true;
        }

        patterns = map.Values.ToArray();
        var nodeList = new List<TrieNode>(Math.Max(1, patterns.Length * 3)) { new() };
        for (int pIndex = 0; pIndex < patterns.Length; pIndex++)
        {
            string pat = patterns[pIndex].Pattern;
            int state = 0;
            foreach (char ch in pat)
            {
                if (!nodeList[state].Next.TryGetValue(ch, out int next))
                {
                    next = nodeList.Count;
                    nodeList[state].Next[ch] = next;
                    nodeList.Add(new TrieNode());
                }
                state = next;
            }
            (nodeList[state].OutputBuilder ??= []).Add(pIndex);
        }

        var queue = new Queue<int>();
        foreach (var (_, child) in nodeList[0].Next)
        {
            nodeList[child].Fail = 0;
            queue.Enqueue(child);
        }

        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            var currentNode = nodeList[current];
            var failOutputs = nodeList[currentNode.Fail].OutputBuilder;
            if (failOutputs is { Count: > 0 })
            {
                (currentNode.OutputBuilder ??= []).AddRange(failOutputs);
            }
            if (currentNode.OutputBuilder is { Count: > 0 })
            {
                currentNode.Outputs = currentNode.OutputBuilder.ToArray();
            }

            foreach (var (ch, child) in currentNode.Next)
            {
                int f = currentNode.Fail;
                while (f != 0 && !nodeList[f].Next.ContainsKey(ch))
                    f = nodeList[f].Fail;
                if (nodeList[f].Next.TryGetValue(ch, out int target) && target != child)
                    nodeList[child].Fail = target;
                else
                    nodeList[child].Fail = 0;
                queue.Enqueue(child);
            }
        }

        foreach (var n in nodeList) n.OutputBuilder = null;
        nodes = nodeList.ToArray();
    }

    public string[] MatchProtectedTerms(string raw)
    {
        if (string.IsNullOrEmpty(raw) || patterns.Length == 0) return [];
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int state = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            while (state != 0 && !nodes[state].Next.ContainsKey(ch))
                state = nodes[state].Fail;
            if (nodes[state].Next.TryGetValue(ch, out int next))
                state = next;
            var outputs = nodes[state].Outputs;
            if (outputs == null) continue;
            for (int k = 0; k < outputs.Length; k++)
            {
                var pat = patterns[outputs[k]];
                if (pat.ProtectedText == null) continue;
                int end = i + 1;
                int start = end - pat.Pattern.Length;
                if (CompiledLexicon.IsTermBoundary(raw, start, end) && seen.Add(pat.ProtectedText))
                    found.Add(pat.ProtectedText);
            }
        }
        return found.ToArray();
    }

    public HashSet<string> MatchObservedTermIds(string normalizedContent)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(normalizedContent) || patterns.Length == 0) return ids;
        int state = 0;
        for (int i = 0; i < normalizedContent.Length; i++)
        {
            char ch = normalizedContent[i];
            while (state != 0 && !nodes[state].Next.ContainsKey(ch))
                state = nodes[state].Fail;
            if (nodes[state].Next.TryGetValue(ch, out int next))
                state = next;
            var outputs = nodes[state].Outputs;
            if (outputs == null) continue;
            for (int k = 0; k < outputs.Length; k++)
            {
                var pat = patterns[outputs[k]];
                if (pat.ObservedTermIds.Count == 0) continue;
                int end = i + 1;
                int start = end - pat.Pattern.Length;
                if (CompiledLexicon.IsTermBoundary(normalizedContent, start, end))
                {
                    foreach (string id in pat.ObservedTermIds) ids.Add(id);
                }
            }
        }
        return ids;
    }

    public LexiconScanResult Scan(string raw, bool applyCorrections = true)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 60000 || patterns.Length == 0)
            return new(new(raw, []), [], []);

        bool runCorrections = applyCorrections && hasCorrections;
        bool[]? protectedSpans = runCorrections ? ConfirmedCorrections.ProtectedSpans(raw) : null;
        List<ConfirmedCorrectionEdit>? candidateEdits = runCorrections ? [] : null;
        var protectedTerms = new List<string>();
        var seenProtected = new HashSet<string>(StringComparer.Ordinal);
        var observedIds = new HashSet<string>(StringComparer.Ordinal);
        bool editsOverflowed = false;

        int state = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            while (state != 0 && !nodes[state].Next.ContainsKey(ch))
                state = nodes[state].Fail;
            if (nodes[state].Next.TryGetValue(ch, out int next))
                state = next;
            var outputs = nodes[state].Outputs;
            if (outputs == null) continue;

            int end = i + 1;
            for (int k = 0; k < outputs.Length; k++)
            {
                var pat = patterns[outputs[k]];
                int start = end - pat.Pattern.Length;

                if (pat.ProtectedText != null && CompiledLexicon.IsTermBoundary(raw, start, end) && seenProtected.Add(pat.ProtectedText))
                    protectedTerms.Add(pat.ProtectedText);

                if (pat.ObservedTermIds.Count > 0 && CompiledLexicon.IsTermBoundary(raw, start, end))
                {
                    foreach (string id in pat.ObservedTermIds) observedIds.Add(id);
                }

                if (runCorrections && !editsOverflowed && pat.CorrectionMapping is { } mapping
                    && ConfirmedCorrections.IsAliasBoundary(raw, start, end)
                    && !protectedSpans!.AsSpan(start, end - start).Contains(true))
                {
                    candidateEdits!.Add(new(start, end - start, mapping.Text, mapping.Id));
                    if (candidateEdits.Count > ConfirmedCorrections.MaxRecordedOccurrences)
                        editsOverflowed = true;
                }
            }
        }

        if (!runCorrections || editsOverflowed || candidateEdits is not { Count: > 0 })
            return new(new(raw, []), protectedTerms.ToArray(), observedIds.ToArray());

        var ordered = candidateEdits.OrderBy(m => m.Start).ThenBy(m => m.Length).ToArray();
        var accepted = new List<ConfirmedCorrectionEdit>();
        for (int i = 0; i < ordered.Length;)
        {
            int next = i + 1, end = ordered[i].Start + ordered[i].Length;
            while (next < ordered.Length && ordered[next].Start < end)
            {
                end = Math.Max(end, ordered[next].Start + ordered[next].Length);
                next++;
            }
            if (next == i + 1) accepted.Add(ordered[i]);
            i = next;
        }

        if (accepted.Count == 0 || raw.Length + accepted.Sum(e => e.Replacement.Length - e.Length) > 60000)
            return new(new(raw, []), protectedTerms.ToArray(), observedIds.ToArray());

        var sb = new StringBuilder(raw);
        foreach (var edit in accepted.AsEnumerable().Reverse())
            sb.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Replacement);

        string finalText = sb.ToString();
        // Re-scan protected terms on the post-correction text so newly corrected domain terms are protected during LLM polish.
        var finalProtected = MatchProtectedTerms(finalText);
        return new(new(finalText, accepted), finalProtected, observedIds.ToArray());
    }
}

/// <summary>
/// Immutable compiled vocabulary snapshot for O(1) lock-free access on recording start and release.
/// Zero SQLite queries and zero DPAPI decryptions ever run on the audio/delivery hot path.
/// </summary>
public sealed class CompiledLexiconSnapshot
{
    public static readonly CompiledLexiconSnapshot Empty = new(
        "default", [], new HashSet<string>(StringComparer.Ordinal), [], null, new UserHabitProfile(), [], 0, AhoCorasickMatcher.Empty, DateTimeOffset.MinValue);

    public string ProjectId { get; }
    public IReadOnlyList<TermData> AllTerms { get; }
    public IReadOnlySet<string> SuppressedKeys { get; }
    public IReadOnlyList<TermData> ApprovedCorrections { get; }
    public DomainProfile? DomainProfile { get; }
    public UserHabitProfile HabitProfile { get; }
    public IReadOnlyList<TermData> PreselectedHotwords { get; }
    public int EligibleHotwordCount { get; }
    public AhoCorasickMatcher Matcher { get; }
    public DateTimeOffset CompiledAt { get; }

    public CompiledLexiconSnapshot(
        string projectId,
        IReadOnlyList<TermData> allTerms,
        IReadOnlySet<string> suppressedKeys,
        IReadOnlyList<TermData> approvedCorrections,
        DomainProfile? domainProfile,
        UserHabitProfile habitProfile,
        IReadOnlyList<TermData> preselectedHotwords,
        int eligibleHotwordCount,
        AhoCorasickMatcher matcher,
        DateTimeOffset compiledAt)
    {
        ProjectId = projectId;
        AllTerms = allTerms;
        SuppressedKeys = suppressedKeys;
        ApprovedCorrections = approvedCorrections;
        DomainProfile = domainProfile;
        HabitProfile = habitProfile;
        PreselectedHotwords = preselectedHotwords;
        EligibleHotwordCount = eligibleHotwordCount;
        Matcher = matcher;
        CompiledAt = compiledAt;
    }
}

/// <summary>
/// Three-tier bounded metabolic lexicon manager (L0 = 200 active hotwords, L1 &lt;= 600 core, L2 &lt;= 150 trial sandbox)
/// and snapshot compiler.
/// </summary>
public static class CompiledLexicon
{
    public const int MaxL0Hotwords = 200;
    public const int MaxL1CoreTerms = 600;
    public const int MaxL2TrialTerms = 150;
    public const int MaxScopeTerms = MaxL1CoreTerms + MaxL2TrialTerms; // 750 hard cap per project scope
    public const int ReservedDomainAndConfusionSlots = 25;
    public const int MaxEvidencePerTerm = 3;
    public const int MaxEvidenceQuoteRunes = 80;
    public const int TrialExpirationDays = 14;
    public const int CoreInactiveDays = 180;
    public const int PromotionRequiredSessions = 3;

    public static bool IsTrialSandbox(TermData term) =>
        term.State != TermState.Disabled
        && (term.State == TermState.Candidate || term.Origin is "Predicted" or "AutoTrial");

    public static bool IsManualProtected(TermData term) =>
        term.State == TermState.Disabled
        || term.Pinned
        || term.Origin is "Manual" or "UserCorrection" or "Imported";

    /// <summary>
    /// Endpoint-aware boundary check: checks ASCII word boundaries only at endpoints that are themselves
    /// ASCII word characters, allowing mixed alphanumeric-CJK terms like "买入A股100手" and units like "100mA"
    /// while preventing substring matches inside identifiers like "SuperJUNA" or "JUNA2".
    /// </summary>
    public static bool IsTermBoundary(string text, int start, int end)
    {
        if (start < 0 || end > text.Length || start >= end) return false;
        char first = text[start];
        if (IsAsciiWord(first) && start > 0)
        {
            char prev = text[start - 1];
            if (IsAsciiLetterOrUnderscore(prev)) return false;
            if (char.IsAsciiDigit(first) && IsAsciiWord(prev)) return false;
            // Allow digit -> letter for units/quantities like "100mA", "50keV", "3dB",
            // unless preceded by an identifier letter+digit token like "v2JUNA".
            if (char.IsAsciiDigit(prev))
            {
                int p = start - 1;
                while (p > 0 && char.IsAsciiDigit(text[p - 1])) p--;
                if (p > 0 && IsAsciiLetterOrUnderscore(text[p - 1])) return false;
            }
        }

        char last = text[end - 1];
        if (IsAsciiWord(last) && end < text.Length && IsAsciiWord(text[end]))
            return false;

        return true;
    }

    private static bool IsAsciiLetterOrUnderscore(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';
    private static bool IsAsciiWord(char c) => IsAsciiLetterOrUnderscore(c) || char.IsAsciiDigit(c);

    public static bool IsShortUnpinnedAsciiAbbreviation(TermData term)
    {
        if (term.Pinned) return false;
        string trimmed = term.Text.Trim();
        return trimmed.Length is 1 or 2 && trimmed.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
    }

    public static List<TermEvidence> CapEvidence(IEnumerable<TermEvidence> evidence, string termText, bool trimQuotes = true)
    {
        var distinct = evidence
            .DistinctBy(e => (e.SegmentId, e.SourceRevision, e.EditRevision, e.SliceStart))
            .ToList();
        if (distinct.Count > MaxEvidencePerTerm)
            distinct = distinct.Skip(distinct.Count - MaxEvidencePerTerm).ToList();
        if (!trimQuotes) return distinct;
        return distinct.Select(e => e with { Quote = TrimEvidenceQuote(e.Quote, termText, MaxEvidenceQuoteRunes) }).ToList();
    }

    public static string TrimEvidenceQuote(string quote, string termText, int maxRunes = MaxEvidenceQuoteRunes)
    {
        if (string.IsNullOrEmpty(quote) || JsonCodec.Count(quote) <= maxRunes) return quote;
        var runes = quote.EnumerateRunes().ToArray();
        if (runes.Length <= maxRunes) return quote;
        if (string.IsNullOrEmpty(termText))
            return string.Concat(runes.Take(maxRunes).Select(r => r.ToString()));

        int utf16Pos = quote.IndexOf(termText, StringComparison.Ordinal);
        if (utf16Pos < 0)
            return string.Concat(runes.Take(maxRunes).Select(r => r.ToString()));

        int runeStart = JsonCodec.Count(quote[..utf16Pos]);
        int termRunes = JsonCodec.Count(termText);
        if (termRunes >= maxRunes)
            return string.Concat(runes.Skip(runeStart).Take(maxRunes).Select(r => r.ToString()));

        int padding = (maxRunes - termRunes) / 2;
        int windowStart = Math.Clamp(runeStart - padding, 0, runes.Length - maxRunes);
        return string.Concat(runes.Skip(windowStart).Take(maxRunes).Select(r => r.ToString()));
    }

    public static DateTimeOffset LastActivity(TermData term) =>
        new[] { term.UpdatedAt, term.LastUsedAt ?? DateTimeOffset.MinValue, term.LastCorrectedAt ?? DateTimeOffset.MinValue }.Max();

    public static double MetabolicScore(TermData term, string project, DateTimeOffset now)
    {
        double baseScore = Lexicon.RankingScore(term, project, now);
        if (term.Origin == "Predicted")
            baseScore += DomainLexicon.Score(term) + (term.PredictionHeardForm.Length > 0 ? 12 : 0);
        else if (term.Origin == "AutoTrial")
            baseScore += 10 + term.Evidence.Count * 4;
        double inactiveDays = Math.Max(0, (now - LastActivity(term)).TotalDays);
        return baseScore * Math.Pow(0.5, inactiveDays / 45.0);
    }

    /// <summary>
    /// Enforces L2 (&lt;= 150, 14-day idle TTL) and L1 (&lt;= 600, 180-day zero-hit demotion) bounds
    /// for a single scope. Manual, pinned, and user-disabled entries are never evicted.
    /// </summary>
    public static (List<TermData> Kept, List<TermData> Evicted) EvictOverflow(
        IReadOnlyList<TermData> scopeTerms,
        string project,
        DateTimeOffset now,
        int incomingManualCount = 0)
    {
        var kept = new List<TermData>(scopeTerms.Count);
        var evicted = new List<TermData>();

        var trial = new List<TermData>();
        var coreProtected = new List<TermData>();
        var coreEvictable = new List<TermData>();

        foreach (var term in scopeTerms)
        {
            if (IsManualProtected(term))
            {
                coreProtected.Add(term);
            }
            else if (IsTrialSandbox(term))
            {
                // Auto trial / predicted terms expire after 14 days without hits.
                if (term.Origin is "Predicted" or "AutoTrial"
                    && term.UsageCount == 0
                    && (now - LastActivity(term)).TotalDays > TrialExpirationDays)
                {
                    evicted.Add(term);
                }
                else
                {
                    trial.Add(term);
                }
            }
            else
            {
                coreEvictable.Add(term);
            }
        }

        if (trial.Count > MaxL2TrialTerms)
        {
            var orderedTrial = trial
                .OrderByDescending(t => MetabolicScore(t, project, now))
                .ThenByDescending(LastActivity)
                .ThenBy(t => t.Id, StringComparer.Ordinal)
                .ToList();
            kept.AddRange(orderedTrial.Take(MaxL2TrialTerms));
            evicted.AddRange(orderedTrial.Skip(MaxL2TrialTerms));
        }
        else
        {
            kept.AddRange(trial);
        }

        kept.AddRange(coreProtected);

        if (coreProtected.Count + coreEvictable.Count >= MaxL1CoreTerms)
        {
            int removedStale = coreEvictable.RemoveAll(t =>
            {
                bool stale = t.UsageCount == 0 && (now - LastActivity(t)).TotalDays > CoreInactiveDays;
                if (stale) evicted.Add(t);
                return stale;
            });
            _ = removedStale;
        }

        int maxAllowedCoreEvictable = Math.Max(0, Math.Min(
            MaxL1CoreTerms - coreProtected.Count,
            MaxScopeTerms - incomingManualCount - coreProtected.Count - Math.Min(trial.Count, MaxL2TrialTerms)));

        if (coreEvictable.Count > maxAllowedCoreEvictable)
        {
            var orderedCore = coreEvictable
                .OrderByDescending(t => MetabolicScore(t, project, now))
                .ThenByDescending(LastActivity)
                .ThenBy(t => t.Id, StringComparer.Ordinal)
                .ToList();
            kept.AddRange(orderedCore.Take(maxAllowedCoreEvictable));
            evicted.AddRange(orderedCore.Skip(maxAllowedCoreEvictable));
        }
        else
        {
            kept.AddRange(coreEvictable);
        }

        // If incoming manual terms still need room and trial terms can yield slots, evict coldest trial terms.
        int overflowForManual = kept.Count + incomingManualCount - MaxScopeTerms;
        if (overflowForManual > 0)
        {
            var removableTrials = kept.Where(t => IsTrialSandbox(t) && !IsManualProtected(t))
                .OrderBy(t => MetabolicScore(t, project, now))
                .ThenBy(LastActivity)
                .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                .Take(overflowForManual)
                .ToHashSet();
            if (removableTrials.Count > 0)
            {
                kept.RemoveAll(t => removableTrials.Contains(t));
                evicted.AddRange(removableTrials);
            }
        }

        return (kept, evicted);
    }

    public static IEnumerable<TermData> EligibleTerms(
        IReadOnlyList<TermData> terms,
        AppSettings settings,
        bool memoryAvailable,
        DomainProfile? domainProfile,
        DateTimeOffset at)
    {
        if (!memoryAvailable || !settings.UseLexicon) return [];
        var scoped = terms.Where(t => t.Scope == settings.ProjectId || t.Scope == "*").ToArray();
        var personal = scoped.Where(t => t.Origin is not ("Predicted" or "AutoTrial") && t.State == TermState.Enabled).ToArray();
        var personalWords = personal.Select(t => Lexicon.WordKey(t.Text)).ToHashSet(StringComparer.Ordinal);
        var globalWords = scoped.Where(t => t.Scope == "*").Select(t => Lexicon.WordKey(t.Text)).ToHashSet(StringComparer.Ordinal);

        IEnumerable<TermData> result = personal;

        if (settings.AdaptiveLearningEnabled && settings.SaveMemory && settings.AllowLearning)
        {
            var autoTrial = scoped.Where(t => t.Origin == "AutoTrial" && t.State == TermState.Enabled
                && (at - LastActivity(t)).TotalDays <= TrialExpirationDays
                && !globalWords.Contains(Lexicon.WordKey(t.Text))
                && !personalWords.Contains(Lexicon.WordKey(t.Text)));
            result = result.Concat(autoTrial);
        }

        if (settings.DomainLexiconEnabled && settings.SaveMemory && settings.AllowLearning)
        {
            var predicted = scoped.Where(t => t.Origin == "Predicted" && t.State == TermState.Enabled
                && DomainLexicon.Active(t, domainProfile, at)
                && !globalWords.Contains(Lexicon.WordKey(t.Text))
                && !personalWords.Contains(Lexicon.WordKey(t.Text))
                && !personalWords.Contains(Lexicon.WordKey(t.PredictionHeardForm)));
            result = result.Concat(predicted);
        }

        return result;
    }

    /// <summary>
    /// Selects at most 200 L0 hotwords with a 25-seat reserve for active domain/confusion/trial terms
    /// and fair exponential-decay score competition for the remaining seats.
    /// </summary>
    public static IReadOnlyList<TermData> SelectHotwords(
        IReadOnlyList<TermData> terms,
        AppSettings settings,
        bool memoryAvailable,
        DomainProfile? domainProfile,
        DateTimeOffset at)
    {
        var eligible = EligibleTerms(terms, settings, memoryAvailable, domainProfile, at).ToArray();
        if (eligible.Length == 0) return [];

        var coreCandidates = eligible.Where(t => t.Origin is not ("Predicted" or "AutoTrial"));
        if (!settings.DynamicLexicon)
        {
            coreCandidates = coreCandidates.Select(t => t with
            {
                UsageCount = 0, CorrectionCount = 0, LastUsedAt = null, LastCorrectedAt = null
            });
        }
        var rankedCore = Lexicon.Select(coreCandidates, settings.ProjectId, at);

        // Reserve up to 25 seats for empirically attested confusion words, active domain hints, and fresh live trials,
        // without starving core terms when core pool is small.
        var sandboxPool = eligible
            .Where(t => t.Origin is "Predicted" or "AutoTrial")
            .GroupBy(t => Lexicon.WordKey(t.Text), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(t => t.PredictionHeardForm.Length > 0)
                .ThenByDescending(t => t.Origin == "AutoTrial")
                .ThenByDescending(DomainLexicon.Score)
                .First())
            .OrderByDescending(t => t.PredictionHeardForm.Length > 0)
            .ThenByDescending(t => t.Origin == "AutoTrial")
            .ThenByDescending(DomainLexicon.Score)
            .ThenBy(t => t.Text, StringComparer.Ordinal)
            .ToArray();

        var reserved = sandboxPool.Take(Math.Min(ReservedDomainAndConfusionSlots, MaxL0Hotwords)).Select(t => FormatSubmittedTerm(t, settings.DynamicLexicon, at)).ToArray();
        int coreSlots = MaxL0Hotwords - reserved.Length;
        var chosenCore = rankedCore.Take(coreSlots).Select(t => FormatSubmittedTerm(t, settings.DynamicLexicon, at)).ToArray();

        return chosenCore.Concat(reserved).ToArray();
    }

    private static TermData FormatSubmittedTerm(TermData term, bool dynamicLexicon, DateTimeOffset at)
    {
        int weight = dynamicLexicon ? Lexicon.EffectiveWeight(term, at) : (term.Origin == "Predicted" ? 1 : Math.Clamp(term.Weight, 1, 5));
        if (IsShortUnpinnedAsciiAbbreviation(term))
            weight = Math.Min(weight, 3);
        return term with { Weight = weight };
    }

    /// <summary>
    /// Builds a complementary &lt;= 400-character ASR context combining active domain topics,
    /// 5-minute same-window continuity tail, and empirically attested confusion/domain terms.
    /// Falls back to Lexicon.Context(hotwords) when no domain topics or previous tail exist.
    /// </summary>
    public static string BuildAsrContext(
        IReadOnlyList<TermData> hotwords,
        DomainProfile? domainProfile,
        string? previousWindowTail,
        DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        bool hasTopics = domainProfile != null && (at - domainProfile.UpdatedAt) < TimeSpan.FromDays(TrialExpirationDays) && domainProfile.Topics.Count > 0;
        string tail = (previousWindowTail ?? "").Trim();
        if (tail.Length > 0 && JsonCodec.Count(tail) > 150)
            tail = string.Concat(tail.EnumerateRunes().TakeLast(150).Select(r => r.ToString()));

        if (!hasTopics && tail.Length == 0)
            return Lexicon.Context(hotwords);

        var sections = new List<string>(3);
        if (hasTopics)
        {
            string topics = string.Join("、", domainProfile!.Topics.OrderByDescending(t => t.Relevance).Select(t => t.Name.Trim()).Where(n => n.Length > 0).Take(4));
            if (topics.Length > 0) sections.Add("当前话题：" + topics);
        }
        if (tail.Length > 0)
        {
            sections.Add("前文语境：" + tail.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' '));
        }

        string prefix = string.Join("；", sections);
        if (JsonCodec.Count(prefix) >= 398)
            return JsonCodec.Take(prefix, 399) + "。";

        // Prioritize confusion terms and non-trivial terms that benefit most from semantic context.
        var prioritizedTerms = hotwords
            .OrderByDescending(t => t.PredictionHeardForm.Length > 0 || t.Origin is "CorrectionLearning" or "AutoPromoted" or "AutoTrial")
            .ThenByDescending(t => t.Weight)
            .Select(t => t.Text)
            .Distinct(StringComparer.Ordinal);

        string result = prefix;
        bool addedTermHeader = false;
        foreach (string word in prioritizedTerms)
        {
            string candidate = addedTermHeader
                ? result + "、" + word
                : (result.Length > 0 ? result + "；易混专名：" + word : "领域词：" + word);
            if (JsonCodec.Count(candidate) > 399) break;
            result = candidate;
            addedTermHeader = true;
        }

        if (result.Length == 0) return "";
        return result[^1] is '。' or '.' or '！' or '？' ? result : result + "。";
    }

    public static CompiledLexiconSnapshot Compile(
        string projectId,
        IReadOnlyList<TermData> allTerms,
        IReadOnlySet<string> suppressedKeys,
        IReadOnlyList<TermData> approvedCorrections,
        DomainProfile? domainProfile,
        UserHabitProfile? habitProfile,
        AppSettings settings,
        bool memoryAvailable,
        DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var habit = habitProfile ?? new UserHabitProfile { ProjectId = projectId, UpdatedAt = at };
        var scopedEnabled = allTerms
            .Where(t => t.State == TermState.Enabled && (t.Scope == "*" || t.Scope == projectId))
            .ToArray();
        var applicableMappings = ConfirmedCorrections.AnalyzeMappings(approvedCorrections, projectId)
            .Where(s => s.Applicable)
            .Select(s => s.Term)
            .GroupBy(t => t.Alias, StringComparer.Ordinal)
            .Select(g => g.OrderBy(t => t.Scope == projectId ? 0 : 1).ThenBy(t => t.Id, StringComparer.Ordinal).First())
            .ToArray();

        var matcher = new AhoCorasickMatcher(scopedEnabled, applicableMappings);
        var hotwords = SelectHotwords(allTerms, settings, memoryAvailable, domainProfile, at);
        int eligibleCount = EligibleTerms(allTerms, settings, memoryAvailable, domainProfile, at)
            .Select(t => Lexicon.WordKey(t.Text))
            .Distinct(StringComparer.Ordinal)
            .Count();

        return new CompiledLexiconSnapshot(
            projectId,
            allTerms,
            suppressedKeys,
            approvedCorrections,
            domainProfile,
            habit,
            hotwords,
            eligibleCount,
            matcher,
            at);
    }
}
