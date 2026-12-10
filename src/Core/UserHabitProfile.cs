using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RealtimeTranscription.Core;

public enum CjkLatinSpacingPreference { Neutral, PreferSpace, PreferCompact }

/// <summary>
/// Ultra-lightweight (&lt; 4 KB) per-project personal formatting and expression habit profile.
/// Uses 30-day half-life exponential decay so preferences adapt smoothly without growing storage.
/// </summary>
public sealed record UserHabitProfile
{
    public const double HalfLifeDays = 30.0;
    public const double MinSpacingObservations = 4.8;
    public const double MinSpacingConsistency = 0.80;
    public const double MinFillerActivationScore = 1.8;

    // Closed safe whitelist of meaningless spoken clause-starters.
    public static readonly IReadOnlyList<string> SafeStarterFillers =
        ["那个，", "就是说，", "然后呢，", "就是，", "其实呢，", "所以说，"];

    private static readonly Regex AttachedUnitOrCode = new(
        @"^(?:ms|us|ns|ps|fs|s|min|h|Hz|kHz|MHz|GHz|THz|eV|keV|MeV|GeV|TeV|mA|uA|nA|pA|A|mV|kV|MV|V|mW|kW|MW|GW|W|mm|cm|nm|um|km|m|mg|kg|g|dB|dBm|ppm|ppb|rpm|mol|Pa|kPa|MPa|GPa|bar|mbar|Torr|K|C|F|J|kJ|N|kN|T|mT|G|B|KB|MB|GB|TB|PB|KiB|MiB|GiB|bit|bps|Mbps|Gbps|px|pt|dp|rem|em)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public string ProjectId { get; init; } = "default";
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public double ShortPeriodAdded { get; init; }
    public double ShortPeriodRemoved { get; init; }
    public double MediumPeriodRemoved { get; init; }
    public double MediumPeriodAdded { get; init; }
    public double CjkLatinSpaceAdded { get; init; }
    public double CjkLatinSpaceRemoved { get; init; }
    public Dictionary<string, double> FillerDeletions { get; init; } = new(StringComparer.Ordinal);
    public HashSet<string> BlockedFillers { get; init; } = new(StringComparer.Ordinal);

    public UserHabitProfile DecayTo(DateTimeOffset now)
    {
        double days = Math.Max(0, (now - UpdatedAt).TotalDays);
        if (days <= 1e-6) return this;
        double factor = Math.Pow(0.5, days / HalfLifeDays);
        var fillers = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in FillerDeletions)
        {
            if (!SafeStarterFillers.Contains(key, StringComparer.Ordinal)) continue;
            double next = value * factor;
            if (next >= 0.05) fillers[key] = Math.Round(next, 4);
        }
        return this with
        {
            UpdatedAt = now,
            ShortPeriodAdded = RoundDecay(ShortPeriodAdded * factor),
            ShortPeriodRemoved = RoundDecay(ShortPeriodRemoved * factor),
            MediumPeriodRemoved = RoundDecay(MediumPeriodRemoved * factor),
            MediumPeriodAdded = RoundDecay(MediumPeriodAdded * factor),
            CjkLatinSpaceAdded = RoundDecay(CjkLatinSpaceAdded * factor),
            CjkLatinSpaceRemoved = RoundDecay(CjkLatinSpaceRemoved * factor),
            FillerDeletions = fillers
        };
    }

    private static double RoundDecay(double value) => value < 0.02 ? 0 : Math.Round(Math.Min(value, 200), 4);

    public int EffectiveMaxOmitRunes(DateTimeOffset? now = null)
    {
        var current = now is { } at ? DecayTo(at) : this;
        double shortTotal = current.ShortPeriodAdded + current.ShortPeriodRemoved;
        if (current.ShortPeriodAdded >= 2.8 && shortTotal > 0 && current.ShortPeriodAdded / shortTotal >= 0.75)
            return 0;
        double medTotal = current.MediumPeriodRemoved + current.MediumPeriodAdded;
        if (current.MediumPeriodRemoved >= 2.8 && medTotal > 0 && current.MediumPeriodRemoved / medTotal >= 0.75)
            return current.MediumPeriodRemoved >= 4.8 ? 26 : 20;
        return 12;
    }

    public CjkLatinSpacingPreference GetSpacingPreference(DateTimeOffset? now = null)
    {
        var current = now is { } at ? DecayTo(at) : this;
        double total = current.CjkLatinSpaceAdded + current.CjkLatinSpaceRemoved;
        if (total < MinSpacingObservations) return CjkLatinSpacingPreference.Neutral;
        if (current.CjkLatinSpaceAdded / total >= MinSpacingConsistency) return CjkLatinSpacingPreference.PreferSpace;
        if (current.CjkLatinSpaceRemoved / total >= MinSpacingConsistency) return CjkLatinSpacingPreference.PreferCompact;
        return CjkLatinSpacingPreference.Neutral;
    }

    public string[] ActiveStarterFillers(DateTimeOffset? now = null)
    {
        var current = now is { } at ? DecayTo(at) : this;
        return SafeStarterFillers
            .Where(f => !current.BlockedFillers.Contains(f)
                && current.FillerDeletions.TryGetValue(f, out double score)
                && score >= MinFillerActivationScore)
            .ToArray();
    }

    public UserHabitProfile BlockFiller(string filler, DateTimeOffset? now = null)
    {
        if (!SafeStarterFillers.Contains(filler, StringComparer.Ordinal)) return this;
        var current = (now is { } at ? DecayTo(at) : this);
        var fillers = new Dictionary<string, double>(current.FillerDeletions, StringComparer.Ordinal);
        fillers.Remove(filler);
        var blocked = new HashSet<string>(current.BlockedFillers, StringComparer.Ordinal) { filler };
        return current with { FillerDeletions = fillers, BlockedFillers = blocked };
    }

    public UserHabitProfile ObserveEdit(string before, string after, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after) || before == after
            || before.Length > 4000 || after.Length > 4000)
            return this;

        var next = DecayTo(now);
        string bTrim = before.Trim(), aTrim = after.Trim();
        if (bTrim.Length == 0 || aTrim.Length == 0) return this;

        double shortAdd = next.ShortPeriodAdded, shortRem = next.ShortPeriodRemoved;
        double medRem = next.MediumPeriodRemoved, medAdd = next.MediumPeriodAdded;

        // 1. Terminal full-stop habit on single-clause Chinese utterances.
        bool bEndsStop = bTrim[^1] is '。' or '.';
        bool aEndsStop = aTrim[^1] is '。' or '.';
        if (bEndsStop != aEndsStop)
        {
            string bCore = bEndsStop ? bTrim[..^1] : bTrim;
            string aCore = aEndsStop ? aTrim[..^1] : aTrim;
            if (bCore.Length > 0 && bCore == aCore
                && bCore.Any(IsHan)
                && !bCore.Any(c => "。.!！?？，,、；;：:\r\n…".Contains(c)))
            {
                int runes = JsonCodec.Count(bCore);
                if (runes <= 12)
                {
                    if (aEndsStop) shortAdd = Math.Min(200, shortAdd + 1.0);
                    else shortRem = Math.Min(200, shortRem + 1.0);
                }
                else if (runes <= 26)
                {
                    if (!aEndsStop) medRem = Math.Min(200, medRem + 1.0);
                    else medAdd = Math.Min(200, medAdd + 1.0);
                }
            }
        }

        // 2. Sentence-initial safe filler removal habit.
        var fillers = new Dictionary<string, double>(next.FillerDeletions, StringComparer.Ordinal);
        foreach (string filler in SafeStarterFillers)
        {
            if (next.BlockedFillers.Contains(filler)) continue;
            if (bTrim.StartsWith(filler, StringComparison.Ordinal)
                && !aTrim.StartsWith(filler, StringComparison.Ordinal)
                && bTrim.Length >= filler.Length + 2)
            {
                string remainder = bTrim[filler.Length..];
                if (PolishRules.Distance(remainder, aTrim) <= Math.Max(2, JsonCodec.Count(remainder) / 4))
                {
                    fillers[filler] = Math.Min(200, (fillers.TryGetValue(filler, out double old) ? old : 0) + 1.0);
                }
            }
        }

        // 3. CJK-Latin spacing preference (excluding attached units and single-letter grades).
        var (addedSpaces, removedSpaces) = DetectCjkLatinSpaceDelta(bTrim, aTrim);
        double spaceAdd = Math.Min(200, next.CjkLatinSpaceAdded + addedSpaces);
        double spaceRem = Math.Min(200, next.CjkLatinSpaceRemoved + removedSpaces);

        if (shortAdd == next.ShortPeriodAdded && shortRem == next.ShortPeriodRemoved
            && medRem == next.MediumPeriodRemoved && medAdd == next.MediumPeriodAdded
            && spaceAdd == next.CjkLatinSpaceAdded && spaceRem == next.CjkLatinSpaceRemoved
            && fillers.Count == next.FillerDeletions.Count
            && fillers.All(kv => next.FillerDeletions.TryGetValue(kv.Key, out double v) && v == kv.Value))
            return this;

        return next with
        {
            UpdatedAt = now,
            ShortPeriodAdded = shortAdd,
            ShortPeriodRemoved = shortRem,
            MediumPeriodRemoved = medRem,
            MediumPeriodAdded = medAdd,
            CjkLatinSpaceAdded = spaceAdd,
            CjkLatinSpaceRemoved = spaceRem,
            FillerDeletions = fillers
        };
    }

    public string ApplySpacing(string text, IEnumerable<string>? protectedTerms = null, DateTimeOffset? now = null)
    {
        var pref = GetSpacingPreference(now);
        if (pref == CjkLatinSpacingPreference.Neutral || text.Length is < 2 or > PolishRules.MaxTextLength)
            return text;

        var mask = ConfirmedCorrections.ProtectedSpans(text);
        foreach (string term in (protectedTerms ?? []).Where(t => t.Length > 0))
        {
            int idx = 0;
            while ((idx = text.IndexOf(term, idx, StringComparison.Ordinal)) >= 0)
            {
                Array.Fill(mask, true, idx, term.Length);
                idx += term.Length;
            }
        }

        var sb = new StringBuilder(text.Length + 16);
        if (pref == CjkLatinSpacingPreference.PreferSpace)
        {
            for (int i = 0; i < text.Length; i++)
            {
                sb.Append(text[i]);
                if (i + 1 >= text.Length || mask[i] || mask[i + 1]) continue;
                if (IsHan(text[i]) && IsAsciiLetter(text[i + 1]) && IsSpaceableLatinTokenForward(text, i + 1))
                    sb.Append(' ');
                else if (IsAsciiLetter(text[i]) && IsHan(text[i + 1]) && IsSpaceableLatinTokenBackward(text, i, text[i + 1]))
                    sb.Append(' ');
            }
            return sb.ToString();
        }

        // PreferCompact: remove single space between Han and spaceable Latin words.
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == ' ' && i > 0 && i + 1 < text.Length && !mask[i]
                && ((IsHan(text[i - 1]) && IsAsciiLetter(text[i + 1]) && IsSpaceableLatinTokenForward(text, i + 1))
                    || (IsAsciiLetter(text[i - 1]) && IsHan(text[i + 1]) && IsSpaceableLatinTokenBackward(text, i - 1, text[i + 1]))))
                continue;
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    [JsonIgnore]
    public string SummaryText
    {
        get
        {
            int omitLimit = EffectiveMaxOmitRunes();
            string punct = omitLimit == 0
                ? "句末标点：短句保留句号"
                : omitLimit > 12
                    ? $"句末标点：≤{omitLimit} 字单句自动省略句号"
                    : "句末标点：默认（≤12 字省略句号）";
            string spacing = GetSpacingPreference() switch
            {
                CjkLatinSpacingPreference.PreferSpace => "中英混排：自动留空格",
                CjkLatinSpacingPreference.PreferCompact => "中英混排：紧凑无空格",
                _ => "中英混排：保持原样"
            };
            var activeFillers = ActiveStarterFillers();
            string fillers = activeFillers.Length == 0
                ? "个人口头禅：默认（「嗯，」「呃，」）"
                : "已习得口头禅瞬时清理：" + string.Join("、", activeFillers.Select(f => $"「{f}」"));
            return $"{punct} · {spacing} · {fillers}";
        }
    }

    private static (int Added, int Removed) DetectCjkLatinSpaceDelta(string before, string after)
    {
        string bCompact = CollapseCjkLatinSpaces(before);
        string aCompact = CollapseCjkLatinSpaces(after);
        // Only count pure spacing edits or very minor edits where CJK-Latin boundaries clearly match.
        if (bCompact != aCompact) return (0, 0);
        int bSpaces = CountCjkLatinSpaces(before);
        int aSpaces = CountCjkLatinSpaces(after);
        return aSpaces > bSpaces ? (Math.Min(3, aSpaces - bSpaces), 0)
            : bSpaces > aSpaces ? (0, Math.Min(3, bSpaces - aSpaces))
            : (0, 0);
    }

    private static string CollapseCjkLatinSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == ' ' && i > 0 && i + 1 < text.Length
                && ((IsHan(text[i - 1]) && IsAsciiLetter(text[i + 1]) && IsSpaceableLatinTokenForward(text, i + 1))
                    || (IsAsciiLetter(text[i - 1]) && IsHan(text[i + 1]) && IsSpaceableLatinTokenBackward(text, i - 1, text[i + 1]))))
                continue;
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static int CountCjkLatinSpaces(string text)
    {
        int count = 0;
        for (int i = 1; i + 1 < text.Length; i++)
        {
            if (text[i] == ' '
                && ((IsHan(text[i - 1]) && IsAsciiLetter(text[i + 1]) && IsSpaceableLatinTokenForward(text, i + 1))
                    || (IsAsciiLetter(text[i - 1]) && IsHan(text[i + 1]) && IsSpaceableLatinTokenBackward(text, i - 1, text[i + 1]))))
                count++;
        }
        return count;
    }

    private static bool IsSpaceableLatinTokenForward(string text, int start)
    {
        int end = start;
        while (end < text.Length && IsTokenChar(text[end])) end++;
        int length = end - start;
        if (length < 2) return false; // Exclude single-letter classifiers like A股, B轮, X光, K线.
        string token = text.Substring(start, length);
        if (token.Any(c => c is '-' or '+' or '#' or '.' or '/')) return false; // Exclude UTF-8, C++, 4H-SiC.
        if (AttachedUnitOrCode.IsMatch(token)) return false;
        return token.All(IsAsciiLetter);
    }

    private static bool IsSpaceableLatinTokenBackward(string text, int lastIndex, char followingHan)
    {
        int start = lastIndex;
        while (start > 0 && IsTokenChar(text[start - 1])) start--;
        int length = lastIndex - start + 1;
        if (length < 2)
        {
            // Single letter followed by Han like "A股", "B轮", "T恤", "K线" must stay attached.
            return false;
        }
        string token = text.Substring(start, length);
        if (token.Any(c => c is '-' or '+' or '#' or '.' or '/')) return false;
        if (char.IsDigit(token[0])) return false; // Exclude 20ms, 4H, 3D打印.
        if (AttachedUnitOrCode.IsMatch(token)) return false;
        _ = followingHan;
        return token.All(IsAsciiLetter);
    }

    private static bool IsHan(char c) => c is >= '\u3400' and <= '\u9fff';
    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsTokenChar(char c) => IsAsciiLetter(c) || char.IsAsciiDigit(c) || c is '_' or '-' or '+' or '#' or '.' or '/';
}

/// <summary>
/// Pure local alignment and comparison algorithms for unprivileged post-delivery learning:
/// (1) bounded 256-char anchor window readback alignment, and
/// (2) self-drawn window backspace/undo + immediate retry utterance comparison.
/// </summary>
public static class PostDeliveryLearning
{
    public const int MaxAnchorReadChars = 256;

    public static (string DeliveredSpan, string EditedSpan)? AlignAnchorWindow(string deliveredText, string observedWindow)
    {
        if (string.IsNullOrWhiteSpace(deliveredText) || string.IsNullOrWhiteSpace(observedWindow))
            return null;
        string delivered = deliveredText.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        string observed = observedWindow.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (delivered.Length < 2 || observed.Length < 2 || delivered.Length > MaxAnchorReadChars || observed.Length > MaxAnchorReadChars * 2)
            return null;
        if (observed.Contains(delivered, StringComparison.Ordinal))
            return null; // Unchanged in target editor.

        // Case 1: The whole observed line/field corresponds to the delivered short utterance.
        int maxLen = Math.Max(JsonCodec.Count(delivered), JsonCodec.Count(observed));
        int fullDist = PolishRules.Distance(delivered, observed);
        if (fullDist > 0 && fullDist <= Math.Max(2, (int)Math.Floor(maxLen * 0.38))
            && Math.Abs(JsonCodec.Count(delivered) - JsonCodec.Count(observed)) <= Math.Max(3, maxLen / 3))
        {
            return (delivered, observed);
        }

        // Case 2: Delivered text was inserted inside a longer line; anchor uniquely by untouched prefix and/or suffix.
        int anchorLen = Math.Min(4, delivered.Length / 2);
        if (anchorLen >= 2)
        {
            int prefixLen = anchorLen;
            if (prefixLen < delivered.Length && char.IsHighSurrogate(delivered[prefixLen - 1])) prefixLen++;
            int suffixStart = delivered.Length - anchorLen;
            if (suffixStart > 0 && char.IsLowSurrogate(delivered[suffixStart])) suffixStart--;
            string prefix = delivered[..prefixLen];
            string suffix = delivered[suffixStart..];
            int pFirst = observed.IndexOf(prefix, StringComparison.Ordinal);
            bool uniquePrefix = pFirst >= 0 && observed.IndexOf(prefix, pFirst + 1, StringComparison.Ordinal) < 0;
            int sFirst = observed.IndexOf(suffix, StringComparison.Ordinal);
            bool uniqueSuffix = sFirst >= 0 && observed.IndexOf(suffix, sFirst + 1, StringComparison.Ordinal) < 0;

            if (uniquePrefix && uniqueSuffix && sFirst + suffix.Length > pFirst)
            {
                string candidate = observed[pFirst..(sFirst + suffix.Length)];
                int dist = PolishRules.Distance(delivered, candidate);
                if (dist > 0 && dist <= Math.Max(2, (int)Math.Floor(JsonCodec.Count(delivered) * 0.40)))
                    return (delivered, candidate);
            }
            else if (uniquePrefix && !bEndsMatch(delivered, observed))
            {
                // Terminal edit (e.g. user deleted/added final period or edited last word at end of line).
                int takeLen = Math.Min(observed.Length - pFirst, delivered.Length + 8);
                if (pFirst + takeLen < observed.Length && takeLen > 0 && char.IsHighSurrogate(observed[pFirst + takeLen - 1])) takeLen--;
                string candidate = observed.Substring(pFirst, takeLen).TrimEnd();
                int dist = PolishRules.Distance(delivered, candidate);
                if (dist > 0 && dist <= Math.Max(2, (int)Math.Floor(JsonCodec.Count(delivered) * 0.35)))
                    return (delivered, candidate);
            }
            else if (uniqueSuffix)
            {
                // Leading edit (e.g. user deleted starter filler or fixed first word).
                int end = sFirst + suffix.Length;
                int start = Math.Max(0, end - delivered.Length - 6);
                // Refine start to minimize edit distance against delivered.
                string best = "";
                int bestDist = int.MaxValue;
                for (int s = start; s <= Math.Min(sFirst, end - 2); s++)
                {
                    if (char.IsLowSurrogate(observed[s])) continue;
                    string sub = observed[s..end];
                    int d = PolishRules.Distance(delivered, sub);
                    if (d < bestDist) { bestDist = d; best = sub; }
                }
                if (bestDist > 0 && bestDist <= Math.Max(2, (int)Math.Floor(JsonCodec.Count(delivered) * 0.35)))
                    return (delivered, best);
            }
        }
        return null;

        static bool bEndsMatch(string a, string b) => a.Length > 0 && b.Length > 0 && a[^1] == b[^1];
    }

    public static IReadOnlyList<CorrectionChange> CompareRetryUtterances(string retractedText, string retryText)
    {
        if (string.IsNullOrWhiteSpace(retractedText) || string.IsNullOrWhiteSpace(retryText)) return [];
        string a = retractedText.Trim(), b = retryText.Trim();
        int lenA = JsonCodec.Count(a), lenB = JsonCodec.Count(b);
        if (lenA < 4 || lenB < 4 || lenA > 300 || lenB > 300) return [];
        int max = Math.Max(lenA, lenB);
        int dist = PolishRules.Distance(a, b);
        if (dist == 0 || dist > (int)Math.Floor(max * 0.35)) return [];
        return CorrectionRules.Detect(a, b);
    }
}
