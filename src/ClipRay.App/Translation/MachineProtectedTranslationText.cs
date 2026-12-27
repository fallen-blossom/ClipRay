using System.Text;
using System.Text.RegularExpressions;

namespace ClipRay.App.Translation;

internal sealed class MachineProtectedTranslationText
{
    private const string WebAddressPattern = @"(?<![A-Za-z0-9_@])(?:https?://)?(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z]{2,24}(?:[/?#][^\s<>]*)?";
    private static readonly Regex ProtectedPattern = new(
        WebAddressPattern + @"|[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]+|\{\{[^{}]+\}\}|\{[^{}]+\}|</?[^>]+>|(?<![\p{L}\p{N}_])@[A-Za-z0-9_][\p{L}\p{N}_.-]*|%(?:\d+\$)?[a-zA-Z]|\b(?:Ctrl|Alt|Shift|Win)(?:\+[A-Za-z0-9]+)+\b|\bF(?:[1-9]|1\d|2[0-4])\b|\b[A-Za-z][A-Za-z0-9]*(?:[._-]\d+)+\b|(?<![A-Za-z0-9_])\d+(?:[.,]\d+)*[xX×]|\b\d+(?:[.,]\d+)*\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SentenceProtectedPattern = new(
        WebAddressPattern + @"|[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]+|\{\{[^{}]+\}\}|\{[^{}]+\}|</?[^>]+>|(?<![\p{L}\p{N}_])@[A-Za-z0-9_][\p{L}\p{N}_.-]*|%(?:\d+\$)?[a-zA-Z]|\b(?:Codex|ChatGPT|Anthropic|OpenAI|Grok|Astra)\b|\b[A-Za-z][A-Za-z0-9]*(?:[._-]\d+)+\b|\b(?:Ctrl|Alt|Shift|Win)(?:\+[A-Za-z0-9]+)+\b|\bF(?:[1-9]|1\d|2[0-4])\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex TargetScriptPattern = new(
        @"[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private MachineProtectedTranslationText(string source, MachineTranslationTextSegment[] segments)
    {
        Source = source;
        Segments = segments;
    }

    public string Source { get; }
    public IReadOnlyList<MachineTranslationTextSegment> Segments { get; }
    public bool HasTargetScriptLiterals { get; private init; }
    private bool IsSentence { get; init; }
    private bool ExplicitJapanese { get; init; }

    public static MachineProtectedTranslationText Create(string source, bool keepSentenceContext = false, bool explicitJapanese = false)
    {
        // Target-script text is a literal span, not evidence that every other phrase
        // in the region is already translated. Japanese Han belongs to its source language.
        var targetLiterals = TargetScriptPattern.Matches(source)
            .Where(match => !IsJapaneseHan(source, match, explicitJapanese)).ToArray();
        var hasTargetScript = targetLiterals.Length > 0;
        if(keepSentenceContext && !hasTargetScript)
        {
            // An independent identity line is metadata, not part of the sentence.
            // Keep OCR-corrupted handles outside the English model while leaving
            // the following complete body intact.
            var identity=Regex.Match(source,@"\A[ \t]*@[A-Za-z0-9_][\p{L}\p{N}_.-]*[ \t]*\r?\n");
            var sentenceSegments = new List<MachineTranslationTextSegment>();
            var body = source;
            if (identity.Success)
            {
                sentenceSegments.Add(new MachineTranslationTextSegment(identity.Value, false));
                body = source[identity.Length..];
            }
            foreach (var part in Regex.Split(body, @"(\r?\n+)").Where(static part => part.Length > 0))
                sentenceSegments.Add(new MachineTranslationTextSegment(part,
                    part.Any(char.IsLetter) && !Regex.IsMatch(part, @"^\r?\n+$")));
            if (sentenceSegments.Count == 0)
                sentenceSegments.Add(new MachineTranslationTextSegment(source, source.Any(char.IsLetter)));
            return new(source, sentenceSegments.ToArray()) {IsSentence=true, ExplicitJapanese=explicitJapanese};
        }
        var segments = new List<MachineTranslationTextSegment>();
        var position = 0;
        var ranges = ProtectedPattern.Matches(source).Where(match => !IsJapaneseHan(source, match, explicitJapanese))
            .Select(match => (Start: match.Index, Length: match.Length)).ToList();
        if (hasTargetScript)
        {
            // Share established brand/code knowledge with the existing request factory.
            // Do not recognize arbitrary capitalization as a brand or add translation terms.
            // Script boundaries also delimit literals such as 中文API说明 even without
            // spaces; Unicode word-boundary regexes alone cannot find those tokens.
            void AddMixedLiteralRanges(int start, int length)
            {
                var fragment = source.Substring(start, length);
                ranges.AddRange(ProtectedPattern.Matches(fragment)
                    .Concat(SentenceProtectedPattern.Matches(fragment))
                    .Where(match => !IsJapaneseHan(fragment, match, explicitJapanese))
                    .Select(match => (start + match.Index, match.Length)));
                ranges.AddRange(VisualTranslationRequestFactory.GetWhitespaceRepairProtectedRanges(fragment)
                    .Where(range => !Regex.IsMatch(fragment.Substring(range.Start, range.Length),
                        @"^[A-Za-z]+(?:-[A-Za-z]+)+$", RegexOptions.CultureInvariant))
                    .Select(range => (start + range.Start, range.Length)));
            }
            var fragmentStart = 0;
            foreach (var literal in targetLiterals)
            {
                AddMixedLiteralRanges(fragmentStart, literal.Index - fragmentStart);
                fragmentStart = literal.Index + literal.Length;
            }
            AddMixedLiteralRanges(fragmentStart, source.Length - fragmentStart);
        }
        var ordered = ranges.OrderBy(range => range.Start).ThenByDescending(range => range.Length).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var start = ordered[index].Start;
            var end = start + ordered[index].Length;
            while (index + 1 < ordered.Length && ordered[index + 1].Start < end)
            {
                index++;
                end = Math.Max(end, ordered[index].Start + ordered[index].Length);
            }
            AddUnprotectedSegment(source[position..start], segments);
            segments.Add(new MachineTranslationTextSegment(source[start..end], false));
            position = end;
        }

        AddUnprotectedSegment(source[position..], segments);
        if (segments.Count == 0)
            segments.Add(new MachineTranslationTextSegment(source, source.Any(char.IsLetter)));
        return new MachineProtectedTranslationText(source, segments.ToArray())
        { ExplicitJapanese=explicitJapanese, HasTargetScriptLiterals=hasTargetScript };
    }

    public bool TryReassemble(IReadOnlyList<string> translatedSegments,out string restored)
    {
        restored=Reassemble(translatedSegments);
        if(!IsSentence) return true;
        foreach(var group in SentenceProtectedPattern.Matches(Source).Where(match => !IsJapaneseHan(Source, match, ExplicitJapanese))
            .Select(match=>match.Value).GroupBy(value=>value,StringComparer.Ordinal))
            if(Regex.Matches(restored,Regex.Escape(group.Key),RegexOptions.CultureInvariant).Count!=group.Count()) return false;
        return true;
    }

    public string Reassemble(IReadOnlyList<string> translatedSegments)
    {
        if (translatedSegments.Count != Segments.Count)
            throw new ArgumentException("Machine translation segment count does not match the source plan.", nameof(translatedSegments));

        var result = new StringBuilder();
        for (var index = 0; index < translatedSegments.Count; index++)
        {
            var source = Segments[index];
            if (!source.ShouldTranslate)
            {
                result.Append(translatedSegments[index]);
                continue;
            }
            // The worker trims its output. Keep source separators so protected numbers
            // and model identifiers cannot merge with adjacent untranslated ASCII.
            var leading = source.Text.Length - source.Text.TrimStart().Length;
            var trailing = source.Text.Length - source.Text.TrimEnd().Length;
            result.Append(source.Text.AsSpan(0, leading));
            result.Append(translatedSegments[index].Trim());
            result.Append(source.Text.AsSpan(source.Text.Length - trailing));
        }
        return result.ToString();
    }

    private static bool IsJapaneseHan(string source, Match match, bool explicitJapanese = false)
    {
        if(!match.Value.All(c => c is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff' or >= '\uf900' and <= '\ufaff')) return false;
        if (explicitJapanese) return true;
        char[] boundaries = ['。','！','？','.','!','?','\n'];
        var begin = source.LastIndexOfAny(boundaries, match.Index) + 1;
        var end = source.IndexOfAny(boundaries, match.Index + match.Length);
        if(end < 0) end = source.Length;
        return source[begin..end].Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\uff66' and <= '\uff9d');
    }

    private static void AddUnprotectedSegment(
        string text,
        ICollection<MachineTranslationTextSegment> segments)
    {
        if (text.Length == 0) return;
        segments.Add(new MachineTranslationTextSegment(text, text.Any(char.IsLetter)));
    }
}

internal sealed record MachineTranslationTextSegment(string Text, bool ShouldTranslate);
