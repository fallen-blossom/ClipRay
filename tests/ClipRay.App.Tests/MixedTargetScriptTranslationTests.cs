using ClipRay.App.Translation;

internal static class MixedTargetScriptTranslationTests
{
    public static void Run()
    {
        MixedFilenameTranslatesTheForeignPhraseForEveryNaturalTextKind();
        ChineseBodyPreservesLiteralsAndTranslatesForeignPhrases();
        ChineseBrandsTechnicalTokensAndExplicitChineseBypassTheModel();
        EnglishBodyRetainsItsFullSentenceContext();
        JapaneseHanRemainsSourceText();
        MixedSegmentsKeepModelAndRepeatedLiteralAlignmentOffsets();
        Console.WriteLine("MIXED_TARGET_SCRIPT_TRANSLATION_PASSED");
    }

    private static void MixedFilenameTranslatesTheForeignPhraseForEveryNaturalTextKind()
    {
        foreach (var kind in new[] { TranslationTextKind.General, TranslationTextKind.UiControl,
            TranslationTextKind.Body, TranslationTextKind.Heading })
        {
            var process = new RecordingProcess(text => text.Trim() == "Study notes" ? "学习笔记"
                : throw new InvalidOperationException("Target-script literal or numeric suffix reached the model: " + text));
            using var provider = new LocalMachineTranslationProvider(process);
            const string source = "Study notes 中文资料 2026";
            var result = Translate(provider, new("auto", "zh", source, textKind: kind));
            Check(result.IsSuccess && result.Status == "machine-completed" && result.Text == "学习笔记 中文资料 2026",
                "A mixed filename was skipped, or a literal/number was changed: " + kind);
            Check(process.Inputs.Count == 1 && process.Inputs[0].Trim() == "Study notes",
                "The natural phrase was fragmented into word translations.");
        }
    }

    private static void ChineseBodyPreservesLiteralsAndTranslatesForeignPhrases()
    {
        var process = new RecordingProcess(text => text.Trim() switch
        {
            "Read the documentation" => "阅读文档",
            "before saving" => "保存之前",
            "well-known" => "广为人知",
            _ => throw new InvalidOperationException("Literal content reached the English model: " + text),
        });
        using var provider = new LocalMachineTranslationProvider(process);
        var result = Translate(provider, new("auto", "zh", "请注意中文说明 Read the documentation 参考资料 before saving 2026",
            textKind: TranslationTextKind.Body));
        Check(result.IsSuccess && result.Text == "请注意中文说明 阅读文档 参考资料 保存之前 2026",
            "Chinese-majority body text lost literals or skipped its foreign phrases.");
        var compound = Translate(provider, new("auto", "zh", "well-known 中文资料"));
        Check(compound.IsSuccess && compound.Text == "广为人知 中文资料",
            "A natural hyphenated word was mistaken for a technical identifier.");
    }

    private static void ChineseBrandsTechnicalTokensAndExplicitChineseBypassTheModel()
    {
        var process = new RecordingProcess(_ => throw new InvalidOperationException("Already-target text started the model."));
        using var provider = new LocalMachineTranslationProvider(process);
        foreach (var source in new[] { "中文直接不翻译。", "我在 Codex 界面看到的中文翻译十分怪异。",
            "请使用 API 和 ChatGPT 保存 2026", "使用API和ChatGPT保存2026", "保存 project_id 与 GPT-6 的 JSON 配置。" })
        {
            var result = Translate(provider, new("auto", "zh", source, textKind: TranslationTextKind.Body));
            Check(result.IsSuccess && result.Text == source && result.Status == "machine-preserved",
                "Chinese plus recognized brands/technical tokens was not retained exactly: " + source);
        }
        var explicitChinese = Translate(provider, new("zh", "zh", "Study notes 中文资料 2026",
            textKind: TranslationTextKind.Body));
        Check(explicitChinese.IsSuccess && explicitChinese.Text == "Study notes 中文资料 2026"
            && explicitChinese.Status == "machine-preserved" && process.Inputs.Count == 0,
            "Explicit Chinese source lost its existing exact-preserve contract.");
    }

    private static void EnglishBodyRetainsItsFullSentenceContext()
    {
        const string source = "Use ChatGPT and Codex with your projects before saving 2026.";
        var process = new RecordingProcess(text => text == source
            ? "保存2026年内容前，结合项目使用ChatGPT和Codex。"
            : throw new InvalidOperationException("A pure English body was fragmented: " + text));
        using var provider = new LocalMachineTranslationProvider(process);
        var result = Translate(provider, new("en", "zh", source, textKind: TranslationTextKind.Body));
        Check(result.IsSuccess && process.Inputs.SequenceEqual([source]),
            "Mixed-target handling replaced the ordinary full-sentence path.");
    }

    private static void JapaneseHanRemainsSourceText()
    {
        var process = new RecordingProcess(text => text.Trim() switch
        {
            "新規保存" => "保存新内容",
            "新しい機能" => "新功能",
            _ => throw new InvalidOperationException("Unexpected Japanese model input: " + text),
        });
        using var provider = new LocalMachineTranslationProvider(process, supportsCommonLanguages: true);
        var han = Translate(provider, new("ja", "zh", "新規保存"));
        var kana = Translate(provider, new("ja", "zh", "新しい機能", textKind: TranslationTextKind.Body));
        Check(han.IsSuccess && han.Text == "保存新内容" && kana.IsSuccess && kana.Text == "新功能"
            && process.Inputs.Count == 2, "Japanese Han was incorrectly preserved as Chinese literal text.");
    }

    private static void MixedSegmentsKeepModelAndRepeatedLiteralAlignmentOffsets()
    {
        const string source = "前缀 Read label 中文资料 中文资料 2026";
        var process = new RecordingProcess(text => text.Trim() == "Read label" ? "  阅读标签  "
            : throw new InvalidOperationException("A protected literal reached the alignment model."),
            new(1, "Read label".Length, 2, "阅读标签".Length));
        using var provider = new LocalMachineTranslationProvider(process);
        var request = new TranslationRequest("auto", "zh", source, textKind: TranslationTextKind.Body)
        { SourceSpans = [new("foreign", 3, "Read label".Length, "Read label")] };
        var result = Translate(provider, request);
        Check(result.IsSuccess && result.Text == "前缀 阅读标签 中文资料 中文资料 2026" && process.ReturnAlignments,
            "Mixed phrase reassembly lost whitespace or alignment requests.");
        Check(result.TextAlignments.Any(item => item.SourceStart == 3 && item.SourceLength == 10
            && item.TargetStart == 3 && item.TargetLength == 4), "Model alignment did not map back to full UTF-16 offsets.");
        foreach (var index in new[] { source.IndexOf("中文资料", StringComparison.Ordinal),
            source.LastIndexOf("中文资料", StringComparison.Ordinal) })
        {
            var alignment = result.TextAlignments.Single(item => item.SourceStart == index && item.SourceLength == 4);
            Check(alignment.Evidence == TranslationStyleAlignmentEvidence.ExactText
                && result.Text.Substring(alignment.TargetStart, alignment.TargetLength) == "中文资料",
                "A repeated preserved literal lost exact span provenance.");
        }
    }

    private static TranslationResult Translate(LocalMachineTranslationProvider provider, TranslationRequest request)
        => provider.TranslateManyAsync([request], default).GetAwaiter().GetResult().Single();

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private sealed class RecordingProcess(Func<string, string> translate,
        TranslationTextAlignment? alignment = null) : IMachineTranslationProcess
    {
        public List<string> Inputs { get; } = [];
        public bool ReturnAlignments { get; private set; }
        public Task<IReadOnlyList<string>> TranslateAsync(MachineTranslationProcessRequest request, CancellationToken token)
            => Task.FromResult<IReadOnlyList<string>>(request.Texts.Select(translate).ToArray());
        public Task<MachineTranslationProcessResult> TranslateWithEvidenceAsync(
            MachineTranslationProcessRequest request, CancellationToken token)
        {
            Inputs.AddRange(request.Texts);
            ReturnAlignments = request.ReturnAlignments;
            var texts = request.Texts.Select(translate).ToArray();
            IReadOnlyList<IReadOnlyList<TranslationTextAlignment>>? alignments = alignment is null ? null
                : request.Texts.Select(_ => (IReadOnlyList<TranslationTextAlignment>)new[] { alignment! }).ToArray();
            return Task.FromResult(new MachineTranslationProcessResult(texts, TextAlignments: alignments));
        }
    }
}
