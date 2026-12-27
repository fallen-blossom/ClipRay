using System.Text.RegularExpressions;

namespace ClipRay.App.Translation;

// A changed character or a pre-existing Chinese substring does not prove that
// a complete instruction was translated. Require evidence of ordinary prose in
// both strings. Retained Latin product names and code are routine.
internal static partial class VisualSourceRemainder
{
    internal const string Failure = "DeepSeek left a source phrase untranslated.";

    internal static bool NeedsCorrection(TranslationResult result) => result.Diagnostic?.Kind is
        TranslationDiagnosticKind.SourceUnchanged or TranslationDiagnosticKind.MissingTargetLanguage
            or TranslationDiagnosticKind.SourcePhraseUntranslated;

    internal static bool Contains(TranslationRequest request, string translated, string? maskedSource = null)
    {
        if (request.Scene is not ("screen_capture" or "social_media")
            || request.TextKind is TranslationTextKind.IdentityMetadata or TranslationTextKind.BrandOrIdentifier
            || request.TargetLanguage is not ("简体中文" or "繁体中文" or "zh" or "zh-CN" or "zh-Hans" or "zh-TW" or "zh-Hant" or "Chinese")
            || !translated.Any(char.IsAsciiLetterLower)
            || !translated.Any(static c => c is >= '\u3400' and <= '\u9fff')) return false;

        var source = maskedSource ?? request.OcrText;
        foreach (Match match in LatinRun().Matches(translated))
        {
            var phrase = match.Value;
            if (!FreeStanding(translated, match.Index, match.Length)
                || !(LooksLikeProse(phrase) || IsInstructionTail(source, phrase))) continue;
            for (var start = 0; (start = source.IndexOf(phrase, start, StringComparison.Ordinal)) >= 0; start += phrase.Length)
                if (FreeStanding(source, start, phrase.Length)) return true;
        }
        return false;
    }

    // Only strong lexical signals warrant a second paid call. An arbitrary
    // English noun may be a name, file or command. Never guess its translation.
    private static bool IsInstructionTail(string source, string phrase)
    {
        // A single retained noun is ambiguous. Only flag common UI objects
        // when the source is a short, plain action + object instruction.
        if (phrase is not ("settings" or "changes" or "updates" or "notifications" or "permissions")) return false;
        var plain = source.Trim().TrimEnd('.', '!', '?');
        if (!plain.EndsWith(phrase, StringComparison.Ordinal)) return false;
        var action = plain[..^phrase.Length].TrimEnd().ToLowerInvariant();
        return action is "open" or "show" or "save" or "apply" or "revert" or "discard" or "review"
            or "change" or "manage" or "check" or "enable" or "disable" or "allow" or "reset";
    }

    private static bool LooksLikeProse(string phrase)
    {
        if (phrase is "today" or "tomorrow" or "yesterday" or "later" or "again" or "ago" or "now"
            or "automatically" or "immediately" or "successfully") return true;
        var words = phrase.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && words.Any(static word => word is
            "the" or "this" or "that" or "these" or "those" or "your" or "you" or "our" or "please"
            or "cannot" or "not" or "could" or "would" or "should" or "will" or "was" or "were"
            or "have" or "has" or "are" or "is" or "again" or "before" or "after" or "automatically"
            or "settings" or "changes" or "notifications" or "updates" or "available");
    }

    private static bool FreeStanding(string text, int start, int length)
    {
        var end = start + length;
        if (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1])
            || "@#%$`'\"<[{_./\\+-=:".Contains(text[start - 1]))) return false;
        if (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || "`'\">]}_/\\+-=(".Contains(text[end])
            || (text[end] == '.' && end + 1 < text.Length && char.IsAsciiLetterOrDigit(text[end + 1])))) return false;
        return true;
    }

    [GeneratedRegex(@"[A-Za-z]+(?:[ \t]+[A-Za-z]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex LatinRun();
}
