using System.Globalization;
using System.Text.RegularExpressions;

namespace ClipRay.App.Translation;

// Repairs only one proved calendar fact repeated as a parenthetical synonym.
// It retains model wording; it is not a translation dictionary or text deduper.
internal static class StandaloneWeekdayRepetition
{
    private const string Day = @"(?:星期|周|礼拜)[一二三四五六日天]";
    private static readonly Regex ParentheticalCopy = new(
        @"\A(?<leading>\s*)(?<first>" + Day + @")\s*(?:\(\s*(?<copy>" + Day
        + @")\s*\)|（\s*(?<copy>" + Day + @")\s*）)(?<trailing>\s*)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static TranslationResult Repair(string source, TranslationResult result)
    {
        if (!result.IsSuccess || result.Status != "machine-completed") return result;
        var day = Array.FindIndex(CultureInfo.InvariantCulture.DateTimeFormat.DayNames,
            name => name.Equals(source.Trim(), StringComparison.OrdinalIgnoreCase));
        if (day < 0) return result;
        var match = ParentheticalCopy.Match(result.Text);
        if (!match.Success || DayNumber(match.Groups["first"].Value) != day
            || DayNumber(match.Groups["copy"].Value) != day) return result;
        var retained = match.Groups["first"];
        return result with
        {
            Text = match.Groups["leading"].Value + retained.Value + match.Groups["trailing"].Value,
            // Retained characters keep their original UTF-16 offsets. Attention
            // into the removed copy cannot style the shorter, repaired target.
            TextAlignments = result.TextAlignments.Where(a => a.TargetStart >= retained.Index
                && a.TargetStart + a.TargetLength <= retained.Index + retained.Length).ToArray(),
        };
    }

    private static int DayNumber(string value) => value[^1] switch
    {
        '日' or '天' => 0, '一' => 1, '二' => 2, '三' => 3,
        '四' => 4, '五' => 5, '六' => 6, _ => -1,
    };
}
