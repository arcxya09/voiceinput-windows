using System.Text;
using System.Text.RegularExpressions;

namespace RealtimeTranscription.Core;

public record ConfirmedCorrectionEdit(int Start, int Length, string Replacement, string TermId);
public record ConfirmedCorrectionResult(string Text, IReadOnlyList<ConfirmedCorrectionEdit> Edits);
public record CorrectionMappingStatus(TermData Term, bool Applicable, string Reason);
public record AppliedCorrectionOccurrence(int Start, string Text);
public record AppliedCorrectionRecord(string SegmentId, string CorrectedText, List<AppliedCorrectionOccurrence> Occurrences);

/// <summary>
/// Applies only mappings whose explicit approval the caller has verified. Alias alone is
/// not approval: imported terms and the old trace-only correction aliases must not be passed here.
/// All matches refer to the original input, so replacement text is never processed recursively.
/// </summary>
public static class ConfirmedCorrections
{
    public const int MaxRecordedOccurrences = 4096;
    private static readonly Regex Numbers = new(@"(?:(?:正|负|負|(?<![A-Za-z0-9])[+\-−±])[ \t]*)?(?:(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+\-−]?[0-9]+)?|[零〇一二三四五六七八九十百千万亿两]+(?:点[零〇一二三四五六七八九]+)?)", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Relations = new(@"[不没无未非否]|n['’]t(?![A-Za-z])|(?<![A-Za-z])(?:cannot|not|no|never|without|neither|nor)(?![A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Quantities = new(@"大于等于|小于等于|不小于|不大于|不少于|不多于|大于|小于|等于|至少|至多|超过|低于|高于|正比|反比|增加|减少|升高|降低|上升|下降|平方|立方|次方|乘以|除以|加上|减去|分之|[正负負+\-−±<>≤≥≠=≈≃≲≳×÷^→←↔]|(?<![A-Za-z])(?:less than|greater than|at least|at most|positive|negative|squared|cubed)(?![A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex TechnicalLexicalStems = new(@"(?<![A-Za-z])(?:[Cc]|[Gg]|clang|vc)\+\+|(?<=[A-Za-z0-9])-(?=[A-Za-z0-9])|正则化?|正交|正态|正弦|正向|正极|正定|负反馈|负极|负载|负压|负离子|非线性|非阻塞|非对称|非晶|非参数|非空|非模态|无监督|无损|无线|无源|无刷|无机|无锁|无状态|无服务器|不确定度|不变性|不动点|不定积分", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    // Match prefixes together with the unit: matching only the "安培" in both
    // "皮安培" and "飞安培" loses the change in magnitude. Symbols stay case-sensitive
    // (mA != MA), while spelled-out English names accept ordinary capitalization.
    // Keep short Chinese unit names contextual so unrelated words containing 米/安/巴
    // are not treated as measurements. Full names and prefixed units are unambiguous.
    private const string ChinesePrefixes = @"(?:昆它|容那|尧它|泽它|艾可萨|拍它|太拉|吉咖|阿托|仄普托|幺科托|柔托|亏科托|[昆容尧泽艾拍太吉兆千百十分厘毫微纳皮飞阿仄幺柔亏])";
    private const string ChineseUnitNames = @"(?:电子伏特|电子伏|帕斯卡|开尔文|坎德拉|贝克勒尔|贝可勒尔|西门子|希沃特|特斯拉|勒克斯|摄氏度|华氏度|球面度|安培|摩尔|弧度|赫兹|牛顿|焦耳|瓦特|库仑|伏特|法拉|欧姆|韦伯|亨利|流明|戈瑞)";
    private const string ChineseShortUnits = @"(?:米|克|秒|安|开|赫|牛|帕|焦|瓦|库|伏|法|欧|西|韦|特|亨|贝|戈|希|升|巴)";
    private const string EnglishPrefixes = @"(?:quetta|ronna|yotta|zetta|exa|peta|tera|giga|mega|kilo|hecto|deca|deka|deci|centi|milli|micro|nano|pico|femto|atto|zepto|yocto|ronto|quecto)";
    private const string EnglishUnitNames = @"(?:electron[ -]?volt|metre|meter|gramme|gram|second|ampere|amp|kelvin|mole|candela|steradian|radian|hertz|newton|pascal|joule|watt|coulomb|volt|farad|ohm|siemens|weber|tesla|henry|henries|lumen|lux|becquerel|gray|sievert|katal|litre|liter|barn|bar)s?";
    private const string SymbolUnits = @"(?:(?:da|[QRYZEPTGMkhdcmunpfazyrqμµ])?(?:mol|kat|rad|eV|Hz|Pa|Wb|Bq|Gy|Sv|cd|sr|lm|lx|W|V|A|K|J|N|C|F|S|T|H|Ω|s|m|g|b|L|l)|deg|rpm)";
    // Pairs are at most 32 Unicode scalars. Interpret this larger pattern: first-use
    // JIT of a compiled runner can consume its 100 ms match budget before scanning.
    private static readonly Regex Units = new(
        ChinesePrefixes + @"[ \t]*(?:" + ChineseUnitNames + "|" + ChineseShortUnits + ")|" + ChineseUnitNames
        + @"|公斤|小时|分钟|百分之|摄氏|华氏|(?<=[零〇一二三四五六七八九十百千万亿两0-9])[ \t]*(?:" + ChineseShortUnits + @"|度|吨)"
        + @"|(?<![A-Za-z])(?i:(?:" + EnglishPrefixes + @"[ -]?)?" + EnglishUnitNames + @"|celsius|fahrenheit)(?![A-Za-z])"
        + @"|(?<![A-Za-z])" + SymbolUnits + @"(?![A-Za-z])|°[CF]|[%％℃℉Ω°]",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static string[] Signature(Regex pattern, string text) => pattern.Matches(text).Select(m => m.Value).ToArray();
    public static bool IsSafePair(string original, string corrected)
    {
        if (!CorrectionRules.ValidPair(original, corrected)) return false;
        try
        {
            // Compare semantic guards in compatibility-normalized form so full-width
            // letters/digits cannot hide a changed unit or English negation. Match/output
            // text itself remains byte-for-byte as explicitly approved by the user.
            string before = original.Normalize(NormalizationForm.FormKC), after = corrected.Normalize(NormalizationForm.FormKC);
            if (!Signature(Numbers, before).SequenceEqual(Signature(Numbers, after))
                || !Signature(Units, before).SequenceEqual(Signature(Units, after)))
                return false;

            bool rawRelationsEqual = Signature(Relations, before).SequenceEqual(Signature(Relations, after), StringComparer.OrdinalIgnoreCase);
            bool rawQuantitiesEqual = Signature(Quantities, before).SequenceEqual(Signature(Quantities, after), StringComparer.OrdinalIgnoreCase);
            if (rawRelationsEqual && rawQuantitiesEqual) return true;

            // Never permit cross-polarity stem swaps (e.g. 正... <-> 负.../非.../无...).
            bool beforeHasPos = before.Contains('正'), afterHasPos = after.Contains('正');
            bool beforeHasNeg = Relations.IsMatch(before) || before.IndexOfAny(['负', '負']) >= 0;
            bool afterHasNeg = Relations.IsMatch(after) || after.IndexOfAny(['负', '負']) >= 0;
            if ((beforeHasPos && afterHasNeg && !afterHasPos) || (beforeHasNeg && afterHasPos && !beforeHasPos))
                return false;

            string beforeSemantic = TechnicalLexicalStems.Replace(before, "技");
            string afterSemantic = TechnicalLexicalStems.Replace(after, "技");
            return (rawRelationsEqual || Signature(Relations, beforeSemantic).SequenceEqual(Signature(Relations, afterSemantic), StringComparer.OrdinalIgnoreCase))
                && (rawQuantitiesEqual || Signature(Quantities, beforeSemantic).SequenceEqual(Signature(Quantities, afterSemantic), StringComparer.OrdinalIgnoreCase));
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    public static IReadOnlyList<CorrectionMappingStatus> AnalyzeMappings(IReadOnlyList<TermData> terms, string projectId)
    {
        var initial = terms.Select(t => new CorrectionMappingStatus(t, false,
            t.State != TermState.Enabled ? "对应词条未启用" : t.Scope != "*" && t.Scope != projectId ? "不属于当前项目"
            : !IsSafePair(t.Alias, t.Text) ? "写法不适合自动纠正，或涉及数字、单位、否定及数量关系变化" : "")).ToArray();
        var usable = initial.Where(s => s.Reason.Length == 0).Select(s => s.Term).ToArray();
        var ambiguous = usable.GroupBy(t => t.Alias, StringComparer.Ordinal)
            .Where(g => g.Select(t => t.Text).Distinct(StringComparer.Ordinal).Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var mappings = usable.Where(t => !ambiguous.Contains(t.Alias))
            .GroupBy(t => t.Alias, StringComparer.Ordinal)
            .Select(g => g.OrderBy(t => t.Scope == projectId ? 0 : 1).ThenBy(t => t.Id, StringComparer.Ordinal).First())
            .OrderBy(t => t.Alias, StringComparer.Ordinal).ToArray();
        var conflicting = new HashSet<string>(StringComparer.Ordinal);
        var byAlias = mappings.ToDictionary(t => t.Alias, StringComparer.Ordinal);
        int maxAliasLength = mappings.Select(t => t.Alias.Length).DefaultIfEmpty(0).Max();
        foreach (var a in mappings)
            for (int start = 0; start < a.Text.Length; start++)
                for (int length = 2; length <= Math.Min(maxAliasLength, a.Text.Length - start); length++)
                    if (byAlias.TryGetValue(a.Text.Substring(start, length), out var b) && WordBoundary(a.Text, start, start + length))
                    { conflicting.Add(a.Alias); conflicting.Add(b.Alias); }
        return initial.Select(s => s.Reason.Length > 0 ? s : ambiguous.Contains(s.Term.Alias)
            ? s with { Reason = "同一旧写法对应多个标准词，需先解决冲突" }
            : conflicting.Contains(s.Term.Alias) ? s with { Reason = "与已启用规则形成替换链、循环或自扩展，需先调整映射" }
            : s with { Applicable = true }).ToArray();
    }

    public static ConfirmedCorrectionResult Apply(string raw, IReadOnlyList<TermData> approvedTerms, string projectId)
    {
        if (raw.Length == 0 || raw.Length > 60000 || approvedTerms.Count == 0) return new(raw, []);
        // Use the same analysis as the vocabulary UI; a term id may have several approved aliases.
        var mappings = AnalyzeMappings(approvedTerms, projectId).Where(s => s.Applicable).Select(s => s.Term)
            .GroupBy(t => t.Alias, StringComparer.Ordinal)
            .Select(g => g.OrderBy(t => t.Scope == projectId ? 0 : 1).ThenBy(t => t.Id, StringComparer.Ordinal).First()).ToArray();
        if (mappings.Length == 0) return new(raw, []);
        var protectedSpans = ProtectedSpans(raw);
        var matches = new List<ConfirmedCorrectionEdit>();
        foreach (var term in mappings)
        {
            int start = 0;
            while ((start = raw.IndexOf(term.Alias, start, StringComparison.Ordinal)) >= 0)
            {
                int end = start + term.Alias.Length;
                if (WordBoundary(raw, start, end) && !protectedSpans.AsSpan(start, end - start).Contains(true))
                    matches.Add(new(start, end - start, term.Text, term.Id));
                start++;
                if (matches.Count > MaxRecordedOccurrences) return new(raw, []);
            }
        }
        // Overlapping aliases are all skipped instead of silently choosing by list order.
        var ordered = matches.OrderBy(m => m.Start).ThenBy(m => m.Length).ToArray();
        var accepted = new List<ConfirmedCorrectionEdit>();
        for (int i = 0; i < ordered.Length;)
        {
            int next = i + 1, end = ordered[i].Start + ordered[i].Length;
            while (next < ordered.Length && ordered[next].Start < end)
            { end = Math.Max(end, ordered[next].Start + ordered[next].Length); next++; }
            if (next == i + 1) accepted.Add(ordered[i]);
            i = next;
        }
        var text = new StringBuilder(raw);
        if (raw.Length + accepted.Sum(e => e.Replacement.Length - e.Length) > 60000) return new(raw, []);
        foreach (var edit in accepted.AsEnumerable().Reverse()) text.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Replacement);
        return new(text.ToString(), accepted);
    }

    public static IReadOnlyList<AppliedCorrectionOccurrence> Remaining(AppliedCorrectionRecord record, string current)
    {
        if (record.CorrectedText.Length > 60000 || record.Occurrences.Count > MaxRecordedOccurrences) return [];
        string original = record.CorrectedText;
        int prefix = 0, suffix = 0;
        while (prefix < original.Length && prefix < current.Length && original[prefix] == current[prefix]) prefix++;
        while (suffix < original.Length - prefix && suffix < current.Length - prefix && original[original.Length - suffix - 1] == current[current.Length - suffix - 1]) suffix++;
        // Count only occurrences whose original automatic replacement can still be verified.
        // User-created copies inside the changed region never become automatic corrections.
        return record.Occurrences.Where(o => o.Start >= 0 && o.Text.Length > 0 && o.Start <= original.Length - o.Text.Length
            && original.AsSpan(o.Start, o.Text.Length).SequenceEqual(o.Text.AsSpan())
            && (o.Start + o.Text.Length <= prefix || o.Start >= original.Length - suffix)).ToArray();
    }

    private static bool LatinWord(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '+' or '#';
    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    internal static bool IsAliasBoundary(string text, int start, int end) => WordBoundary(text, start, end);
    private static bool WordBoundary(string text, int start, int end) =>
        !(start > 0 && LatinWord(text[start]) && LatinWord(text[start - 1]))
        && !(end < text.Length && LatinWord(text[end - 1]) && LatinWord(text[end]));

    // Scan the whole turn, not individual ASR sentences: a quote or code block may span them.
    // An unmatched opener protects the remaining text conservatively.
    internal static bool[] ProtectedSpans(string text)
    {
        var mask = new bool[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            int end = -1;
            if (Escaped(text, i)) continue;
            if (text[i] is '`' or '~' or '$')
            {
                int run = 1;
                while (i + run < text.Length && text[i + run] == text[i]) run++;
                if (text[i] == '~' && run < 3) continue;
                if (text[i] == '$' && run == 1 && IsCurrencyAmount(text, i)) continue;
                string marker = new(text[i], run);
                int close = FindClose(text, marker, i + run);
                if (text[i] == '$' && run == 1 && close < 0) continue;
                end = close < 0 ? text.Length : close + run;
            }
            else
            {
                char close = text[i] switch { '"' => '"', '“' => '”', '‘' => '’', '「' => '」', '『' => '』', '(' => ')', '（' => '）', '[' => ']', '\'' => '\'', _ => '\0' };
                if (close == '\0') continue;
                // An apostrophe inside an English word (don't) or a trailing English plural possessive (users')
                // does not start a quoted span.
                if (text[i] == '\'' && i > 0 && (
                    (i + 1 < text.Length && char.IsLetterOrDigit(text[i - 1]) && char.IsLetterOrDigit(text[i + 1]))
                    || ((text[i - 1] is 's' or 'S') && i >= 2 && IsAsciiLetter(text[i - 2]) && (i + 1 == text.Length || !IsAsciiLetter(text[i + 1])))))
                    continue;
                int at;
                if (text[i] is '(' or '（' or '[')
                {
                    int depth = 1; at = i + 1;
                    for (; at < text.Length; at++)
                    {
                        if (Escaped(text, at)) continue;
                        if (text[at] == text[i]) depth++;
                        if (text[at] == close && --depth == 0) break;
                    }
                    if (at == text.Length) at = -1;
                }
                else at = FindClose(text, close.ToString(), i + 1);
                end = at < 0 ? text.Length : at + 1;
            }
            Array.Fill(mask, true, i, end - i);
            i = end - 1;
        }
        return mask;
    }

    private static bool IsCurrencyAmount(string text, int dollarIndex)
    {
        int p = dollarIndex + 1;
        while (p < text.Length && text[p] == ' ') p++;
        if (p >= text.Length || !char.IsAsciiDigit(text[p])) return false;
        while (p < text.Length && (char.IsAsciiDigit(text[p]) || (text[p] is '.' or ',' && p + 1 < text.Length && char.IsAsciiDigit(text[p + 1])))) p++;
        if (p < text.Length && text[p] is 'k' or 'K' or 'm' or 'M' or 'b' or 'B' && (p + 1 == text.Length || !char.IsLetterOrDigit(text[p + 1]))) p++;
        return p >= text.Length || text[p] != '$';
    }
    private static int FindClose(string text, string marker, int start)
    {
        while ((start = text.IndexOf(marker, start, StringComparison.Ordinal)) >= 0)
        {
            if (!Escaped(text, start)) return start;
            start += marker.Length;
        }
        return -1;
    }
    private static bool Escaped(string text, int at)
    {
        int slashes = 0;
        while (at > 0 && text[--at] == '\\') slashes++;
        return slashes % 2 != 0;
    }
}
