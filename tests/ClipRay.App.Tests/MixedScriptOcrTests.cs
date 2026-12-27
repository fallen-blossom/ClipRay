using RapidOcrNet;
using ClipRay.App.Ocr;

internal static class MixedScriptOcrTests
{
    public static void Run()
    {
        foreach (var cpus in new[] { 1, 2, 4, 8, 12, 16, 24, 64 })
        {
            var live = OcrExecutionPolicy.LineScheduling(cpus, false);
            var selected = OcrExecutionPolicy.LineScheduling(cpus, true);
            if (live.ConcurrentLines > 4 || selected.ConcurrentLines > 12 ||
                selected.ConcurrentLines * selected.SessionThreads > cpus ||
                (cpus >= 16 && (selected.SessionThreads != 1 || selected.ConcurrentLines > cpus / 2)))
                throw new Exception("Line scheduling oversubscribed the machine or changed live capture.");
        }
        var first = new OcrWord("S ...", new(1127, 495, 88, 51)) { IsDetectedLine = true };
        var second = new OcrWord("Jaden Hicks", new(1291, 508, 150, 40)) { IsDetectedLine = true };
        var lines = OcrBlockGrouping.GroupWords([first, second]);
        if (lines.Count != 2 || !ReferenceEquals(lines[0].Words[0], first) || !ReferenceEquals(lines[1].Words[0], second))
            throw new Exception("Independent detector lines were horizontally merged or lost provenance.");
        var words = OcrBlockGrouping.GroupWords([
            new("ordinary", new(20, 20, 80, 20)), new("sentence", new(110, 20, 80, 20))]);
        if (words.Count != 1 || words[0].Text != "ordinary sentence")
            throw new Exception("Word-level OCR no longer forms a sentence line.");
        Check("@mira · 2h", "ミナ @mira · 2h", .97, "cjk", true);
        Check("@mira · 2h", "민아 @mira · 2h", .96, "korean", true);
        Check("@mira · 2h", "ミナ @mira2 · 2h", .97, "cjk", false);
        Check("@mira · 2h", "ミナ @mira · 2h", .3, "cjk", false);
        Check("@mira · 2h", "口 @mira · 2h", .97, "cjk", false);
        Check("Open settings", "Open settings", .99, "cjk", false);
        Check("@mira · 2h", "Mina @mira · 2h", .97, "latin", false);
        Check("Open Center", "Open 设置 Center", .976, "cjk", true);
        Check("Open Center", "Open 设置Center2", .976, "cjk", false);
        Check("Version 1.3", "Version 版本 13", .977, "cjk", false);
        ScriptOcrCandidate[] pairs = [new("File", .924, "latin"), new("파일 File", .897, "korean")];
        var nativeScores = new float[] { .999f, .995f, .6f, .99f, .99f, .7f, .99f };
        var readings = new Dictionary<string, TextLine>
        {
            ["korean"] = new() { Chars = "파일 File".Select(c => c.ToString()).ToArray(), CharScores = nativeScores },
        };
        if (ScriptOcrSelection.SelectWithReview(pairs, readings).AlternativeText != "File"
            || ScriptOcrSelection.SelectWithReview(pairs).Candidate?.Text != "File")
            throw new Exception("A strong independent script prefix needs per-glyph evidence when the whole score is weak.");
        nativeScores[1] = .41f;
        if (ScriptOcrSelection.SelectWithReview(pairs, readings).Candidate?.Text != "File")
            throw new Exception("A weak extra glyph won without evidence.");

        Review("Language", 25, [10, 11, 13, 15, 17, 19, 21, 23], true);
        Review("Help", 17, [1, 4, 5, 7], true);
        Review("Open  Center", 32, [1, 4, 6, 8, 10, 19, 21, 23, 24, 26, 28, 29], true);
        Review("Open Center", 23, [1, 4, 6, 8, 10, 12, 14, 16, 18, 20, 21], false);
        Review("Open Center", 23, [1, 4, 6, 8, 10, 12, 14, 16, 18, 20, 21], false, 4);
        Review("Open Center", 23, [1, 4, 6, 8, 10, 12, 14, 16, 18, 20, 21], true, 6);
        Review("Open", 12, [1, 4, 7, 7], true);
        Review("Open", 12, [1, 4, 7], true);
        Review("Open", 12, [1, 4, 7, 12], true);
        Review("API", 9, [1, 4, 7], true);
        Console.WriteLine("Mixed-script completeness and disagreement checks passed.");
    }

    private static void Review(string text, int width, int[] columns, bool expected, int weak = -1)
    {
        var scores = Enumerable.Repeat(.999f, text.Length).ToArray();
        if (weak >= 0) scores[weak] = .65f;
        var candidate = ScriptOcrCandidate.FromRecognition(text, scores, "latin");
        var line = new TextLine
        {
            Chars = text.Select(c => c.ToString()).ToArray(), CharCols = columns,
            CharScores = scores, ColCount = width,
        };
        if (ScriptOcrSelection.NeedsScriptReview(candidate, line) != expected)
            throw new Exception($"Incorrect script review for {text} with {width} columns, weak token {weak}.");
    }

    private static void Check(string partial, string full, double confidence, string script, bool chooseFull)
    {
        var result = ScriptOcrSelection.SelectWithReview([
            new(partial, .985, "latin"), new(full, confidence, script)]);
        if (result.Candidate?.Text != (chooseFull ? full : partial)
            || result.AlternativeText != (chooseFull ? partial : null))
            throw new Exception("Mixed-script selection or retained alternative differed from the contract.");
    }
}
