using System.Globalization;
using System.Text.RegularExpressions;

namespace ClipRay.App.Translation;

// A narrow typed exception to literal numeral comparison. It never removes
// arbitrary numbers from prose, filenames, or model identifiers.
internal static class ClockTranslationIntegrity
{
    private const string Numeral = @"(?:[0-9]{1,2}|[零〇一二两三四五六七八九十]{1,3})";
    private static readonly Regex SourceClock = new(@"\A\s*(?<hour>[0-9]{1,2}):(?<minute>[0-9]{2})\s*(?<period>AM|PM)\s*\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex TargetClock = new(
        @"\A\s*(?<period>凌晨|早上|上午|中午|下午|晚上|午夜)?\s*(?<hour>" + Numeral
        + @")\s*(?:(?<colon>[:：])|[点时])\s*(?:(?<minute>" + Numeral + @")\s*分?|(?<half>半)|整)?\s*\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // null means the syntax is outside the proven clock subset: the original
    // invariant checks still own it. false means two parsed clocks differ.
    internal static bool? Equivalent(string source, string target)
    {
        var original = SourceClock.Match(source); var translated = TargetClock.Match(target);
        if (!original.Success || !translated.Success) return null;
        var hour = int.Parse(original.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(original.Groups["minute"].Value, CultureInfo.InvariantCulture);
        if (hour is < 1 or > 12 || minute > 59) return null;
        var expected = (hour % 12 + (original.Groups["period"].Value.Equals("PM", StringComparison.OrdinalIgnoreCase) ? 12 : 0)) * 60 + minute;
        var actualHour = ParseNumeral(translated.Groups["hour"].Value);
        var actualMinute = translated.Groups["half"].Success ? 30
            : translated.Groups["minute"].Success ? ParseNumeral(translated.Groups["minute"].Value) : 0;
        if (actualHour is < 0 or > 23 || actualMinute is < 0 or > 59) return null;
        if (translated.Groups["colon"].Success && !translated.Groups["minute"].Success) return null;
        switch (translated.Groups["period"].Value)
        {
            case "凌晨": case "早上": case "上午":
                if (actualHour > 12) return null;
                actualHour %= 12; break;
            case "下午": case "晚上":
                if (actualHour is < 1 or > 12) return null;
                actualHour = actualHour % 12 + 12; break;
            case "中午":
                if (actualHour != 12) return null;
                break;
            case "午夜":
                if (actualHour is not (0 or 12)) return null;
                actualHour = 0; break;
            default:
                // A bare 2 o'clock does not establish AM versus PM. Only an
                // unambiguous 24-hour clock can certify this conversion.
                if (actualHour is >= 1 and <= 12) return null;
                break;
        }
        return actualHour * 60 + actualMinute == expected;
    }

    // Correct only an explicit, opposite half-day in an otherwise identical
    // standalone clock. Prose, missing periods and changed hour/minute are not
    // inferred. The existing equivalence check remains the final authority.
    internal static ClockPeriodCorrection? CorrectPeriod(string source, string target)
    {
        if (Equivalent(source, target) is not false) return null;
        var original = SourceClock.Match(source); var translated = TargetClock.Match(target);
        if (!original.Success || !translated.Success || !translated.Groups["period"].Success) return null;
        var hour = int.Parse(original.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(original.Groups["minute"].Value, CultureInfo.InvariantCulture);
        var targetHour = ParseNumeral(translated.Groups["hour"].Value);
        var targetMinute = translated.Groups["half"].Success ? 30
            : translated.Groups["minute"].Success ? ParseNumeral(translated.Groups["minute"].Value) : 0;
        if (hour is < 1 or > 12 || minute > 59 || targetHour != hour || targetMinute != minute) return null;
        var period = translated.Groups["period"];
        var format = CultureInfo.GetCultureInfo("zh-CN").DateTimeFormat;
        var correctedPeriod = original.Groups["period"].Value.Equals("PM", StringComparison.OrdinalIgnoreCase)
            ? format.PMDesignator : format.AMDesignator;
        // Keep the source's compact clock notation. Expanding h:mm into Chinese
        // hour/minute units needlessly shrinks a normal time-column label.
        // This applies only to a proved wrong period; correct model wording stays.
        var leading = target[..(target.Length - target.TrimStart().Length)];
        var trailing = target[target.TrimEnd().Length..];
        var corrected = leading + correctedPeriod + original.Groups["hour"].Value + ":"
            + original.Groups["minute"].Value + trailing;
        if (Equivalent(source, corrected) is not true) return null;
        TranslationTextAlignment Map(Group sourceValue, int targetStart, int targetLength)
        {
            return new(sourceValue.Index, sourceValue.Length, targetStart, targetLength,
                Evidence: TranslationStyleAlignmentEvidence.TypedValue);
        }
        var hourStart = leading.Length + correctedPeriod.Length;
        return new(corrected, [Map(original.Groups["hour"], hourStart, original.Groups["hour"].Length),
            Map(original.Groups["minute"], hourStart + original.Groups["hour"].Length + 1, original.Groups["minute"].Length),
            Map(original.Groups["period"], leading.Length, correctedPeriod.Length)]);
    }

    private static int ParseNumeral(string value)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var digits)) return digits;
        static int Digit(char c) => c == '两' ? 2 : c == '〇' ? 0 : "零一二三四五六七八九".IndexOf(c);
        var ten = value.IndexOf('十');
        if (ten < 0) return value.Length == 1 ? Digit(value[0])
            : value.Length == 2 && Digit(value[0]) == 0 ? Digit(value[1]) : -1;
        if (ten > 1 || value.Length - ten > 2) return -1;
        var tens = ten == 0 ? 1 : Digit(value[0]);
        var units = ten == value.Length - 1 ? 0 : Digit(value[ten + 1]);
        return tens is >= 1 and <= 5 && units >= 0 ? tens * 10 + units : -1;
    }
}

internal sealed record ClockPeriodCorrection(string Text, IReadOnlyList<TranslationTextAlignment> Alignments);
