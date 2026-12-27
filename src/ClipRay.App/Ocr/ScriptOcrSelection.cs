using RapidOcrNet;

namespace ClipRay.App.Ocr;

public sealed record ScriptOcrCandidate(string Text, double Confidence, string Script)
{
    public bool HasRawConfidence { get; init; } = true;
    internal static ScriptOcrCandidate FromRecognition(string text,float[]? scores,string script)
    { var score=OcrQualityPolicy.RawConfidence(scores);return new(text,score??0,script) { HasRawConfidence=score.HasValue }; }
}
public sealed record ScriptOcrSelectionResult(ScriptOcrCandidate? Candidate, string? AlternativeText = null);

public static class ScriptOcrSelection
{
    // CTC scores only describe characters the recognizer emitted. A very
    // confident English word can occupy half a bilingual label. Check unclaimed
    // columns before allowing the Latin model to stand on its own.
    internal static bool NeedsScriptReview(ScriptOcrCandidate candidate, TextLine line)
    {
        if (!candidate.HasRawConfidence || candidate.Script != "latin" || !double.IsFinite(candidate.Confidence)
            || candidate.Text.Count(char.IsLetter) < 4 || candidate.Text.Any(c => c >= '\u0250')
            || line.Chars is not { Length: > 0 } chars || line.CharCols is not { } columns
            || line.CharScores is not { } scores || columns.Length != chars.Length
            || scores.Length != chars.Length || line.ColCount <= 0) return true;

        var previous = -1;
        var visible = 0;
        double confidence = 0;
        for (var i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            if (column < 0 || column >= line.ColCount || (i > 0 && column <= columns[i - 1])
                || !float.IsFinite(scores[i])) return true;
            if (string.IsNullOrWhiteSpace(chars[i])) continue;
            // A native glyph normally spans several steps. Whitespace tokens
            // must not conceal a skipped phrase in the middle of the line.
            if (previous < 0 ? column >= 4 : column - previous >= 7) return true;
            previous = column;
            visible++;
            confidence += scores[i];
        }
        if (visible == 0 || line.ColCount - previous - 1 >= 4) return true;
        // A weak space alone frequently pulls down an otherwise clear sentence.
        return candidate.Confidence < .99 && (candidate.Confidence < .95 || confidence / visible < .99);
    }

    public static string RestoreReadingOrder(string text, string script)
    {
        if (script != "arabic") return text;
        // Arabic glyphs are emitted in visual order; Latin/numeric spans keep
        // their internal left-to-right order, including version punctuation.
        var spans = System.Text.RegularExpressions.Regex.Matches(text, @"[A-Za-z0-9]+(?:[._:/+-][A-Za-z0-9]+)*|.",
            System.Text.RegularExpressions.RegexOptions.Singleline).Select(match => match.Value).ToArray();
        return string.Concat(spans.Reverse());
    }
    public static ScriptOcrCandidate? Select(IReadOnlyList<ScriptOcrCandidate> candidates) => SelectWithReview(candidates).Candidate;

    public static ScriptOcrSelectionResult SelectWithReview(IReadOnlyList<ScriptOcrCandidate> candidates) =>
        SelectWithReview(candidates, null);

    internal static ScriptOcrSelectionResult SelectWithReview(IReadOnlyList<ScriptOcrCandidate> candidates,
        IReadOnlyDictionary<string, TextLine>? lines)
    {
        var completeCandidates = candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate.Text)
            && double.IsFinite(candidate.Confidence)
            && MatchesScript(candidate)).ToArray();
        var longest = completeCandidates.Select(candidate => candidate.Text.Count(char.IsLetterOrDigit)).DefaultIfEmpty().Max();
        // A recognizer returning only a fraction of a shared full-line crop
        // cannot win on the confidence of its few surviving characters.
        var baseline = completeCandidates.Where(candidate => candidate.Text.Count(char.IsLetterOrDigit) >= longest / 5)
        .OrderByDescending(candidate => candidate.Confidence)
        .ThenByDescending(candidate => candidate.Script == "latin")
        .FirstOrDefault();
        if (baseline is null || baseline.Script != "latin") return new(baseline);
        var fuller = completeCandidates.Where(candidate => candidate.Script is "cjk" or "korean"
                && (candidate.Confidence >= .9 || HasStrongSupplement(candidate, lines))
                && AddsNativeTextWithoutChangingLatin(candidate, baseline.Text))
            .OrderByDescending(candidate => candidate.Text.Count(char.IsLetterOrDigit)).FirstOrDefault();
        // The score floor is a review heuristic, not a calibrated probability.
        // Preserve both readings: extra script content must be checked against the image.
        return fuller is null ? new(baseline) : new(fuller, baseline.Text);
    }

    private static bool IsNative(string script, char c) => script switch
    {
        "cjk" => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff',
        "korean" => ScriptSupplementalOcr.ContainsHangul(c.ToString()),
        _ => false,
    };

    // Weak spaces and Latin strokes may dilute the whole-line score. Only
    // accept the extra script if its glyphs themselves have strong evidence.
    private static bool HasStrongSupplement(ScriptOcrCandidate candidate, IReadOnlyDictionary<string, TextLine>? lines)
    {
        if (candidate.Confidence < .8 || lines is null || !lines.TryGetValue(candidate.Script, out var line)
            || line.Chars is not { } chars || line.CharScores is not { } scores || chars.Length != scores.Length
            || string.Concat(chars) != candidate.Text) return false;
        var native = 0;
        for (var i = 0; i < chars.Length; i++)
        {
            if (!chars[i].Any(c => IsNative(candidate.Script, c))) continue;
            if (!float.IsFinite(scores[i]) || scores[i] < .98f) return false;
            native++;
        }
        return native >= 2;
    }

    private static bool AddsNativeTextWithoutChangingLatin(ScriptOcrCandidate candidate, string latin)
    {
        var full = string.Concat(candidate.Text.Where(c => !char.IsWhiteSpace(c)));
        var partial = string.Concat(latin.Where(c => !char.IsWhiteSpace(c)));
        if (partial.Length == 0) return false;
        var index = full.IndexOf(partial, StringComparison.Ordinal);
        bool Native(char c) => IsNative(candidate.Script, c);
        if (index >= 0)
        {
            var added = (full[..index] + full[(index + partial.Length)..]).Where(char.IsLetterOrDigit).ToArray();
            return added.Length >= 2 && added.All(Native);
        }
        // Native words may occur between two Latin spans. Every identifier,
        // digit and punctuation mark must survive that insertion unchanged.
        return full.Count(Native) >= 2 && string.Concat(full.Where(c => !Native(c))) == partial;
    }

    private static bool MatchesScript(ScriptOcrCandidate candidate) => candidate.Script switch
    {
        "korean" => ScriptSupplementalOcr.ContainsHangul(candidate.Text),
        "cyrillic" => candidate.Text.Count(c => c is >= '\u0400' and <= '\u052f') >= 2,
        "arabic" => candidate.Text.Count(c => c is >= '\u0600' and <= '\u06ff'
            or >= '\u0750' and <= '\u077f' or >= '\u08a0' and <= '\u08ff') >= 2,
        "cjk" => candidate.Text.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff'),
        "latin" => true,
        _ => false
    };
}
