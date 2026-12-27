using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class MachineCalendarIntegrityTests
{
    public static void OcrHandleNoiseDoesNotEnterTheModel()
    {
        using var provider = new LocalMachineTranslationProvider(new NoisyHandleProcess());
        const string handle = "@mvpate120Ø0";
        var result = provider.TranslateManyAsync([new TranslationRequest("auto", "zh",
            handle + "\nViews do not represent my employer.", textKind: TranslationTextKind.Body)], default)
            .GetAwaiter().GetResult()[0];
        if (!result.IsSuccess || !result.Text.Contains(handle) || !result.Text.Contains("意见"))
            throw new Exception("An OCR-corrupted account was shortened or caused body translation to be rejected.");
        using var counters = new LocalMachineTranslationProvider(new RejectProcess());
        var identifiers = counters.TranslateManyAsync(new[]{ "8b87b26", "19d53f4" }.Select(text => new TranslationRequest("auto", "zh", text)).ToArray(), default).GetAwaiter().GetResult();
        if (identifiers.Any(result => !result.IsSuccess || result.Status != "machine-preserved"))
            throw new Exception("A commit identifier reached the model.");
        var counter = counters.TranslateManyAsync([new TranslationRequest("auto", "zh", "u24",
            textKind: TranslationTextKind.UiControl),new TranslationRequest("auto","zh","t13",textKind:TranslationTextKind.UiControl)], default).GetAwaiter().GetResult();
        if (counter.Any(result=>!result.IsSuccess || result.Status != "machine-preserved") || counter[0].Text!="u24" || counter[1].Text!="t13")
            throw new Exception("An OCR-prefixed numeric social counter reached the model.");
    }

    private sealed class NoisyHandleProcess : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token)
        {
            if (request.Texts.Any(text => text.Contains('@') || text.Contains('Ø')))
                throw new Exception("Account noise reached model input.");
            return Task.FromResult<IReadOnlyList<string>>(request.Texts.Select(_ => "意见不代表我的雇主。").ToArray());
        }
    }

    public static void CalendarNamesCanBecomeNumericMonths()
    {
        StandaloneClockConversionsKeepTimeValue();
        StandaloneClockPeriodUsesItsSourceFact();
        StandaloneWeekdayDoesNotRepeatItsParentheticalCopy();
        foreach (var pair in new[] {
            ("At the end of May, sales reached 10.", "5月底，销量达到10。"),
            ("Since January, we have 20 users.", "自1月以来，我们有20名用户。"),
            ("Released on May 12.", "5月12日发布。"),
            ("Released on 12 May.", "5月12日发布。"),
            ("In December and May we shipped updates.", "12月和5月发布了更新。") })
            if (TranslationContentIntegrity.FindMismatch(pair.Item1, pair.Item2) is not null)
                throw new Exception("A correct named calendar month conversion was rejected: " + pair.Item1);
        foreach (var pair in new[] {
            ("At the end of May, sales reached 10.", "5月底，销量达到11。"),
            ("At the end of May.", "6月底。"),
            ("At the end of May.", "5月底，还有5。"),
            ("May I use it?", "我能使用5月吗？"),
            ("March toward home.", "3月走回家。"),
            ("It may work.", "它在5月可以工作。") })
            if (TranslationContentIntegrity.FindMismatch(pair.Item1, pair.Item2) is null)
                throw new Exception("An invented or changed number was accepted: " + pair.Item1);
    }

    private static void StandaloneWeekdayDoesNotRepeatItsParentheticalCopy()
    {
        foreach (var pair in new[] {
            ("Sunday", "星期日( 星期日)", "星期日"),
            ("Monday", "星期一（周一）", "星期一"),
            ("Sunday", "  周日（星期天）  ", "  周日  ") })
            if (StandaloneWeekdayRepetition.Repair(pair.Item1, new(true, pair.Item2, "machine-completed")).Text != pair.Item3)
                throw new Exception("Equivalent weekday repair changed the model's retained wording or whitespace.");
        foreach (var pair in new[] {
            ("Sunday Sunday", "星期日( 星期日)"), ("Sunday.txt", "星期日( 星期日).txt"),
            ("Sunday notes", "星期日( 星期日)"), ("Sunday", "星期日(星期一)"),
            ("Sunday", "星期一(星期一)"), ("Sunday", "星期日(休息日)"),
            ("Sunday", "星期日星期日"), ("Sunday", "星期日(星期日)，保留备注"),
            ("Sunday", "星期日(星期日）") })
        {
            var original = new TranslationResult(true, pair.Item2, "machine-completed");
            if (!ReferenceEquals(original, StandaloneWeekdayRepetition.Repair(pair.Item1, original)))
                throw new Exception("Weekday repair cropped a filename, repeated source, mismatched fact, or other content.");
        }
        using var provider = new LocalMachineTranslationProvider(new WeekdayAttentionProcess());
        var request = new TranslationRequest("en", "zh", "Sunday", textKind: TranslationTextKind.Body)
            { SourceSpans = [new("day", 0, 6, "Sunday")] };
        var result = provider.TranslateManyAsync([request], default).GetAwaiter().GetResult().Single();
        if (!result.IsSuccess || result.Text != "星期日" || result.Status != "machine-completed")
            throw new Exception("A single weekday retained the model's duplicate parenthetical translation.");
        if (result.TextAlignments.Count != 2 || result.TextAlignments.Any(a => a.TargetStart + a.TargetLength > result.Text.Length))
            throw new Exception("Weekday repair lost the retained span or kept alignment into deleted text.");
        Console.WriteLine("STANDALONE_WEEKDAY_REPETITION_PASSED");
    }

    private sealed class WeekdayAttentionProcess : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token)
            => throw new Exception("Alignment-aware translation was expected.");
        public Task<MachineTranslationProcessResult> TranslateWithEvidenceAsync(MachineTranslationProcessRequest request, CancellationToken token)
        {
            if (!request.ReturnAlignments) throw new Exception("The styled weekday did not request alignment evidence.");
            return Task.FromResult(new MachineTranslationProcessResult(["星期日( 星期日)"], TextAlignments:
                [[new(0, 6, 0, 2), new(0, 6, 2, 1), new(0, 6, 7, 1)]]));
        }
    }

    private static void StandaloneClockConversionsKeepTimeValue()
    {
        // The first two candidates were recorded from the bundled CPU model.
        foreach (var pair in new[] {
            ("2:00 AM", "凌晨两点"), ("2:00 PM", "下午两点"),
            ("12:30 AM", "上午12时30分"), ("12:00 PM", "中午十二点整"),
            ("01:30 AM", "凌晨一点半"), ("11:45 PM", "晚上十一点四十五分"),
            ("2:00 PM", "14:00") })
            if (TranslationContentIntegrity.FindMismatch(pair.Item1, pair.Item2) is not null)
                throw new Exception("A same-value standalone clock translation was rejected: " + pair.Item1);
        foreach (var pair in new[] {
            ("2:00 AM", "凌晨三点"), ("2:00 AM", "下午2:00"),
            ("2:30 PM", "下午两点"), ("12:30 AM", "中午十二点半"),
            ("2:00 AM", "凌晨两点，还有3次"), ("Hello 2.", "你好两点"),
            ("Keep XR-17 at 2:00 AM.", "凌晨两点保留XR-18。") })
            if (TranslationContentIntegrity.FindMismatch(pair.Item1, pair.Item2) is null)
                throw new Exception("A clock exception accepted changed content: " + pair.Item1);

        using var provider = new LocalMachineTranslationProvider(new FixedTranslationProcess("凌晨两点"));
        var translated = provider.TranslateManyAsync([new TranslationRequest("en", "zh", "2:00 AM",
            textKind: TranslationTextKind.Body)], default).GetAwaiter().GetResult().Single();
        if (!translated.IsSuccess || translated.Text != "凌晨两点" || translated.Status != "machine-completed")
            throw new Exception("A recorded correct model clock output still became missing translation.");
        Console.WriteLine("STANDALONE_CLOCK_INTEGRITY_PASSED");
    }

    private static void StandaloneClockPeriodUsesItsSourceFact()
    {
        // Recorded raw CPU output for 10:30 PM has the opposite half-day.
        // Recovery must correct that typed fact, not accept the wrong clock.
        using var provider = new LocalMachineTranslationProvider(new FixedTranslationProcess("上午10时30分"));
        var result = provider.TranslateManyAsync([new("en", "zh", "10:30 PM", textKind: TranslationTextKind.Body)], default)
            .GetAwaiter().GetResult().Single();
        if (!result.IsSuccess || result.Text != "下午10:30"
            || TranslationContentIntegrity.FindMismatch("10:30 PM", result.Text) is not null)
            throw new Exception("A standalone clock with unchanged hour/minute did not recover its explicit PM fact.");
        foreach (var (source, candidate, expected) in new[] {
            ("2:00 AM", "晚上两点", "上午2:00"),
            ("12:30 AM", "中午12时30分", "上午12:30"),
            ("12:00 PM", "上午12点整", "下午12:00"),
            ("01:30 AM", "晚上1点半", "上午01:30") })
        {
            var correction = ClockTranslationIntegrity.CorrectPeriod(source, candidate);
            if (correction?.Text != expected || ClockTranslationIntegrity.Equivalent(source, correction.Text) is not true)
                throw new Exception("Typed clock repair changed or failed a proved half-day fact: " + source);
        }
        foreach (var (source, candidate) in new[] {
            ("10:30 PM", "上午11时30分"), ("10:30 PM", "上午10时31分"),
            ("10:30 PM", "10时30分"), ("10:30 PM", "下午10时30分"),
            ("10:30 PM", "上午10时30分，还有3次"), ("10:30 PM", "夜间10时30分"),
            ("Meet at 10:30 PM", "上午10时30分"), ("10:30 PM.txt", "上午10时30分"),
            ("K7_10:30 PM", "上午10时30分"), ("10:30 PM UTC", "上午10时30分"),
            ("13:30 PM", "上午13时30分"), ("10:60 PM", "上午10时60分"),
            ("Q", "上午10时30分"), ("2e", "上午10时30分"), ("2x", "上午10时30分") })
            if (ClockTranslationIntegrity.CorrectPeriod(source, candidate) is not null)
                throw new Exception("Clock repair inferred or cropped unproved content: " + source);

        var styledRequest = new TranslationRequest("en", "zh", "10:30 PM", textKind: TranslationTextKind.Body)
            { SourceSpans = [new("period", 6, 2, "PM")] };
        using var attention = new LocalMachineTranslationProvider(new ClockAttentionProcess("上午10时30分"));
        var corrected = attention.TranslateManyAsync([styledRequest], default).GetAwaiter().GetResult().Single();
        if (!corrected.IsSuccess || corrected.TextAlignments.Count != 3
            || corrected.TextAlignments.Any(a => a.Evidence != TranslationStyleAlignmentEvidence.TypedValue
                || !TranslationStyleResolver.ValidRange(a.SourceStart, a.SourceLength, styledRequest.OcrText.Length)
                || !TranslationStyleResolver.ValidRange(a.TargetStart, a.TargetLength, corrected.Text.Length))
            || !corrected.TextAlignments.Any(a => a.SourceStart == 6 && a.SourceLength == 2 && a.TargetStart == 0 && a.TargetLength == 2)
            || (int)TranslationStyleAlignmentEvidence.LexicalAnchorAttention != 3
            || (int)TranslationStyleAlignmentEvidence.TypedValue != 4)
            throw new Exception("Corrected clock claimed stale model attention or changed existing wire enum values.");
        using var correctAttention = new LocalMachineTranslationProvider(new ClockAttentionProcess("晚上10时30分"));
        var unchanged = correctAttention.TranslateManyAsync([styledRequest], default).GetAwaiter().GetResult().Single();
        if (!unchanged.IsSuccess || unchanged.Text != "晚上10时30分"
            || unchanged.TextAlignments.Single().Evidence != TranslationStyleAlignmentEvidence.ModelAttention)
            throw new Exception("An already correct model clock lost wording or its actual attention.");
        using var unsupported = new LocalMachineTranslationProvider(new RejectProcess());
        if (unsupported.TranslateManyAsync([new("en", "fr", "10:30 PM")], default)
            .GetAwaiter().GetResult().Single().Status != "machine-language-pair-unavailable")
            throw new Exception("Chinese clock correction escaped the supported target-language boundary.");
        Console.WriteLine("STANDALONE_CLOCK_PERIOD_PASSED");
    }

    private sealed class ClockAttentionProcess(string text) : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token)
            => throw new Exception("Clock styling must request real alignment evidence.");
        public Task<MachineTranslationProcessResult> TranslateWithEvidenceAsync(MachineTranslationProcessRequest request,
            CancellationToken token) => Task.FromResult(new MachineTranslationProcessResult([text],
                TextAlignments: [[new(6, 2, 0, 2)]]));
    }

    public static void WrittenNumberConversionKeepsExplicitNumerals()
    {
        const string source = "The blue train leaves at eight. Keep ticket XR-17 until arrival.";
        const string correct = "蓝色列车在8点出发。请保留XR-17车票直到到达。";
        if (TranslationContentIntegrity.FindMismatch(source, correct) is not null)
            throw new Exception("Writing 'eight' as 8 rejected an otherwise intact ticket number.");
        if (TranslationContentIntegrity.FindMismatch(source,
                "蓝色列车在9点出发。请保留XR-17车票直到到达。") is null
            || TranslationContentIntegrity.FindMismatch(source,
                "蓝色列车在8点出发。请保留XR-18车票直到到达。") is null
            || TranslationContentIntegrity.FindMismatch("Hello.", "你好7。") is null)
            throw new Exception("A changed explicit number or invented number passed integrity validation.");

        using var provider = new LocalMachineTranslationProvider(new FixedTranslationProcess(correct));
        var result = provider.TranslateManyAsync([new TranslationRequest("en", "zh", source,
            textKind: TranslationTextKind.Body)], default).GetAwaiter().GetResult()[0];
        if (!result.IsSuccess || result.Text != correct)
            throw new Exception("The machine provider rejected a valid written-number conversion.");
    }

    public static void ConjoinedOcrDigitsRemainNumericInvariants()
    {
        const string source = "Keep ticketXR-17until arrival.";
        const string correct = "请保留 XR-17 车票直到到达。";
        if (TranslationContentIntegrity.FindMismatch(source, correct) is not null)
            throw new Exception("OCR-conjoined ticket digits were mistaken for an invented number.");
        if (TranslationContentIntegrity.FindMismatch(source, "请保留 XR-18 车票直到到达。")
                != TranslationInvariantMismatch.ModelToken
            || TranslationContentIntegrity.FindMismatch(source, "请保留 XR-17 车票直到 2020 年。")
                != TranslationInvariantMismatch.Number)
            throw new Exception("Changed or invented digits escaped the OCR-conjoined numeric guard.");
        if (TranslationContentIntegrity.FindMismatch(source, "请保留 AB-17 车票直到到达。")
            != TranslationInvariantMismatch.ModelToken)
            throw new Exception("A changed OCR-conjoined identifier escaped integrity validation.");
    }

    private sealed class FixedTranslationProcess(string translation) : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(request.Texts.Select(_ => translation).ToArray());
    }

    public static void WebAddressesAndAgesBypassTheModel()
    {
        using var provider = new LocalMachineTranslationProvider(new RejectProcess());
        foreach (var text in new[] { "donvitocodes.com/coworker", "https://github.com/donvito", "·2h", "3d",
            "donvitocodes.com/coworker\ngithub.com/donvito/codex-..." })
        {
            var region = new VisualTextRegion("sample", text, [], new PixelRect(0,0,400,30),
                VisualTextRole.Body, VisualStructureConfidence.High);
            var request = VisualTranslationRequestFactory.Create([region], "zh", DeepSeekModels.Flash)[0];
            var result = provider.TranslateManyAsync([request], default).GetAwaiter().GetResult()[0];
            if (!result.IsSuccess || result.Text != text || result.Status != "machine-preserved")
                throw new Exception("A web address or compact age was sent to the model: " + text);
        }
    }

    public static void InlineWebAddressesStayOutOfModelInput()
    {
        using var provider = new LocalMachineTranslationProvider(new InlineProcess());
        var result = provider.TranslateManyAsync([new TranslationRequest("en", "zh",
            "Visit donvitocodes.com/coworker for updates.")], default).GetAwaiter().GetResult()[0];
        if (!result.IsSuccess || !result.Text.Contains("donvitocodes.com/coworker", StringComparison.Ordinal)
            || !result.Text.Contains("访问", StringComparison.Ordinal))
            throw new Exception("Inline address protection lost the URL or surrounding translated prose.");
    }

    private sealed class InlineProcess : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token)
        {
            if (request.Texts.Any(text => text.Contains("donvitocodes", StringComparison.Ordinal)))
                throw new Exception("A URL was included in machine model input.");
            return Task.FromResult<IReadOnlyList<string>>(request.Texts.Select(text => text.Contains("Visit") ? "访问" : "获取更新。").ToArray());
        }
    }

    public static void FailedTranslationEvidenceCannotChangeResults()
    {
        var calls = 0;
        using var provider = new LocalMachineTranslationProvider(new InventedNumberProcess(), (source, restored, mismatch) =>
        {
            if (source != "Hello." || restored != "你好2020。" || mismatch != TranslationInvariantMismatch.Number)
                throw new Exception("Unexpected evidence payload.");
            calls++;
            throw new System.IO.IOException("An unavailable evidence destination must not change the result.");
        });
        var result = provider.TranslateManyAsync([new TranslationRequest("en", "zh", "Hello.")], default)
            .GetAwaiter().GetResult()[0];
        if (calls != 1 || result.IsSuccess || result.Status != "machine-content-integrity-failed")
            throw new Exception("Optional failure evidence affected integrity enforcement.");
    }

    public static void ProtectedFailureRecordsRejectedCandidateWithoutChangingResult()
    {
        const string source = "The redtrain leavesat nine.Keepticket XR-17 until arrival.";
        const string candidate = "红色列车九点出发，请保留 XR-17 车票。";
        var calls = 0;
        using var provider = new LocalMachineTranslationProvider(new FixedTranslationProcess(candidate),
            onProtectedFailure: (original, restored) =>
            {
                if (original != source || restored != candidate)
                    throw new Exception("Protected failure evidence lost the rejected candidate.");
                calls++;
                throw new System.IO.IOException("Diagnostic writes cannot affect translation results.");
            });
        var result = provider.TranslateManyAsync([new TranslationRequest("en", "zh", source,
            textKind: TranslationTextKind.Body)], default).GetAwaiter().GetResult()[0];
        if (calls != 1 || result.IsSuccess || result.Status != "machine-protected-content-failed")
            throw new Exception("A sentence-shaped OCR domain did not produce protected failure evidence.");
    }

    private sealed class InventedNumberProcess : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(request.Texts.Select(_ => "你好2020。").ToArray());
    }

    private sealed class RejectProcess : IMachineTranslationProcess
    {
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Protected UI text must bypass the model.");
    }
}
