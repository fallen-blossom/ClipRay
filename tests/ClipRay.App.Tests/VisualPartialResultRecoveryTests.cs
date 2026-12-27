using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ClipRay.App.Infrastructure;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Security;
using ClipRay.App.Translation;

internal static class VisualPartialResultRecoveryTests
{
    public static void PreserveLiteralsWithoutSwallowingForeignPhrases()
    {
        foreach (var phrase in new[] { "儲存檔案 OpenAI", "環境設定 OpenAI", "儲存檔案" })
        {
            var block = TranslationBlockContract.Create([new TranslationRequest("auto", "简体中文", phrase,
                textKind: TranslationTextKind.Heading, scene: "screen_capture")]);
            Check(!TranslationBlockContract.CanBypassModel(block[0])
                && TranslationBlockContract.TryParseResults(block, JsonSerializer.Serialize(new { b0 = phrase }), out var echo)
                && !echo[0].IsSuccess, "Unconverted Han text was reported as a preserved identifier.");
        }
        var requests = new[] { "Ctrl+Shift+P", "请使用 API 和 ChatGPT 保存", "中文 Read the documentation",
            "Ctrl+S", "Home", "設定を変更", "Press Ctrl+S", "Change settings 中文", "環境設定", "儲存檔案" }
            .Select(text => new TranslationRequest("auto", "简体中文", text,
                textKind: TranslationTextKind.Body, scene: "screen_capture")).ToArray();
        using var handler = new ScriptedHandler((_, payload, _) =>
        {
            Check(PromptIds(payload).SequenceEqual(["b1", "b2", "b4", "b5", "b6", "b7", "b8", "b9"]),
                "A literal reached the model or a natural phrase was suppressed.");
            return Task.FromResult(Response(
                "{\"b1\":\"请使用 API 和 ChatGPT 保存\",\"b8\":\"环境设置\",\"b9\":\"保存文件\",\"b2\":\"中文 阅读文档\",\"b4\":\"主页\",\"b5\":\"更改设置\",\"b6\":\"按 Ctrl+S\",\"b7\":\"更改设置 中文\"}"));
        });
        var provider = new DeepSeekTranslationProvider(new Vault(), handler);
        var results = provider.TranslateBlocksAsync(requests, "alias", CancellationToken.None).GetAwaiter().GetResult();
        Check(handler.Calls == 1 && results.All(r => r.IsSuccess)
            && results.Select(r => r.Text).SequenceEqual(["Ctrl+Shift+P", "请使用 API 和 ChatGPT 保存", "中文 阅读文档",
                "Ctrl+S", "主页", "更改设置", "按 Ctrl+S", "更改设置 中文", "环境设置", "保存文件"]), "Visual literal routing lost text or order.");
        Check(results.Count(r => r.SemanticOutcome == TranslationSemanticOutcome.IntentionallyPreserved) == 3,
            "Literal preservation is not a translated region.");
    }

    public static void LiveCorrectionWaitsForNextFrame()
    {
        var requests = new TranslationRequest[] {
            new("auto", "简体中文", "中文 Read the instructions", textKind: TranslationTextKind.Body, scene: "screen_capture"),
            new("auto", "简体中文", "Home", textKind: TranslationTextKind.UiControl, scene: "screen_capture") };
        using var handler = new ScriptedHandler((call, payload, _) =>
        {
            if (call == 1) return Task.FromResult(Response("{\"b0\":\"中文：Read the instructions.\",\"b1\":\"主页\"}"));
            Check(PromptIds(payload).Length == 1 && payload.Contains("previous answer", StringComparison.Ordinal),
                "The next frame must correct only the echoed request.");
            return Task.FromResult(Response("{\"b0\":\"中文 阅读说明\"}"));
        });
        var provider = new DeepSeekTranslationProvider(new Vault(), handler, deferVisualPartialRetries: true);
        var cache = new LiveTranslationRequestCache(async (route, missing, token) =>
            new(await provider.TranslateBlocksAsync(missing, "alias", token), new(route, 0, 0, 0)));
        TranslationBatchOutcome Read() => cache.TranslateAsync(TranslationRouteKind.DeepSeekFlash, requests,
            CancellationToken.None).GetAwaiter().GetResult();
        var first = Read();
        Check(!first.Results[0].IsSuccess && first.Results[1].IsSuccess && handler.Calls == 1,
            "A punctuation-only change is not a translation. Live siblings must not wait for retries.");
        var second = Read();
        Check(second.Results[0].Text == "中文 阅读说明" && second.Results[1].Text == "主页" && handler.Calls == 2,
            "Live failed region did not recover on the next pass.");
    }

    public static void PartiallyUntranslatedProse()
    {
        static TranslationRequest Visual(string value) =>
            new("auto", "简体中文", value, textKind: TranslationTextKind.Body, scene: "screen_capture");
        foreach (var (source, answer) in new[] {
            ("Select 语言 today", "选择语言 today"), ("Open your settings", "打开 your settings"),
            ("Read the guide before you continue", "请仔细阅读指南 before you continue"),
            ("Open settings", "打开 settings"), ("Save changes", "保存 changes"),
            ("Please try again", "请 try again") })
            Check(VisualSourceRemainder.Contains(Visual(source), answer), "A translated prefix concealed an ordinary source phrase.");
        foreach (var literal in new[] {
            "Visual Studio Code", "Google Cloud", "OpenAI", "ChatGPT", "Developer API", "PowerShell",
            "https://example.net/today", "today.txt", "current_settings", "C:\\notes\\today",
            "@today", "{{today}}", "today()", "\u0060try again\u0060", "Ctrl+S", "git status", "now.js" })
            Check(!VisualSourceRemainder.Contains(Visual("Open " + literal), "打开 " + literal),
                "A protected or technical literal was treated as ordinary prose: " + literal);
        foreach (var literal in new[] { "{action: save changes, enabled: true}", "<a title=\"save changes, please\">" })
        {
            var blocks = TranslationBlockContract.Create([Visual("Run " + literal)]);
            var masked = blocks[0].ProtectedText.Text.Replace("Run ", "运行 ", StringComparison.Ordinal);
            Check(TranslationBlockContract.TryParse(blocks, JsonSerializer.Serialize(new { b0 = masked }), out var result)
                && result.Single() == "运行 " + literal, "A protected phrase was treated as a failed translation.");
        }
        Check(!VisualSourceRemainder.Contains(Visual("Read the guide"), "阅读指南 today"),
            "Unrelated output was incorrectly classified as a retained source span.");

        foreach (var recover in new[] { true, false })
        {
            using var handler = new ScriptedHandler((call, payload, _) =>
            {
                if (call == 1) return Task.FromResult(Response("{\"b0\":\"帮助\",\"b1\":\"选择语言 today\"}"));
                Check(PromptIds(payload).SequenceEqual(["b1"]) && payload.Contains("previous answer", StringComparison.Ordinal),
                    "A partial translation did not receive a focused correction.");
                return Task.FromResult(Response(recover ? "{\"b1\":\"今天选择语言\"}" : "{\"b1\":\"选择语言 today\"}"));
            });
            var provider = new DeepSeekTranslationProvider(new Vault(), handler);
            var results = provider.TranslateBlocksAsync([Visual("Help"), Visual("Select 语言 today")], "alias", default)
                .GetAwaiter().GetResult();
            Check(handler.Calls == 2 && results[0].Text == "帮助" && results[1].IsSuccess == recover
                && results[1].CostEstimate?.RequestCount == 2, "Correction lost a completed sibling or usage.");
            if (!recover)
                Check(TranslationStatusText.CountProviderFailures(results).ContainsKey("source-fragment"),
                    "A repeated source fragment became an unqualified success.");
        }
    }

    public static void RepeatedLabelsKeepPositionsAndContext()
    {
        foreach (var age in new[] { "15m", "15min", "15 min" })
        {
            var row = VisualTextRegionBuilder.Build([new ClipRay.App.Ocr.OcrTextBlock(
                "Noah @noah·" + age, new(12, 16, 220, 30), [])]);
            var account = VisualTranslationRequestFactory.Create(row, "简体中文", DeepSeekModels.Flash).Single();
            Check(account.TextKind == TranslationTextKind.IdentityMetadata, "An account row became editable prose.");
            var masked = TranslationBlockContract.Create([account]);
            Check(TranslationBlockContract.TryParse(masked, JsonSerializer.Serialize(new
                { b0 = masked[0].ProtectedText.Text.Replace("Noah", "诺亚", StringComparison.Ordinal) }), out var parsed)
                && parsed.Single() == "诺亚 @noah·15分钟前", "The minute suffix was partially replaced.");
        }
        var duration = VisualTextRegionBuilder.Build([new ClipRay.App.Ocr.OcrTextBlock(
            "Wait 15min before you try again.", new(12, 16, 380, 30), [])]);
        Check(VisualTranslationRequestFactory.Create(duration, "简体中文", DeepSeekModels.Flash).Single()
            .TextKind == TranslationTextKind.Body, "A duration hid an instruction.");

        var first = Requests()[0];
        var mixed = new TranslationRequest("auto", "简体中文", "语言 Language", textKind: TranslationTextKind.UiControl, scene: "screen_capture");
        var context = new TranslationRequest(first.SourceLanguage, first.TargetLanguage, first.OcrText,
            first.Model, first.TextKind, first.Scene, "This is a keyboard key.");
        var styled = first with { SourceSpans = [new("s0", 0, 4, first.OcrText)] };
        TranslationRequest[] requests = [first, mixed, first with { }, styled, context, mixed, styled with { SourceSpans = [new("s0", 0, 4, "Home")] }];
        using var handler = new ScriptedHandler((call, payload, _) =>
        {
            using var json = JsonDocument.Parse(payload);
            var system = json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            Check(system.Contains("bilingual label", StringComparison.Ordinal), "A bilingual label lost its translation policy.");
            if (call == 1)
            {
                Check(PromptIds(payload).SequenceEqual(["b0", "b1", "b2", "b3"]),
                    "Repeated regions were not coalesced, or different context and style merged.");
                Check(system.Contains("target_text", StringComparison.Ordinal), "Styled input lost alignment instructions.");
                return Task.FromResult(Response("{\"b0\":\"主页\",\"b1\":\"语言 Language\",\"b2\":\"首页\",\"b3\":\"起始键\"}"));
            }
            Check(PromptIds(payload).SequenceEqual(["b1"]) && !system.Contains("target_text", StringComparison.Ordinal),
                "Only the repeated echo should be retried, without the unrelated style contract.");
            return Task.FromResult(Response("{\"b1\":\"语言\"}"));
        });
        var provider = new DeepSeekTranslationProvider(new Vault(), handler);
        var results = provider.TranslateBlocksAsync(requests, "alias", default).GetAwaiter().GetResult();
        Check(handler.Calls == 2 && results.Count == requests.Length && results.All(item => item.IsSuccess)
            && results.All(item => item.CostEstimate?.RequestCount == 2)
            && results.Select(item => item.Text).SequenceEqual(["主页","语言","主页","首页","起始键","语言","首页"]),
            "Provider, correction cost or output order changed for repeated labels.");
        var varied = VisualBatchOccurrences.Create([first, styled, styled with { SourceSpans = [new("s1", 1, 2, "om")] },
            new("English", "Japanese", "Home", first.Model, first.TextKind, first.Scene),
            new("English", "Chinese", "Home", first.Model, TranslationTextKind.Body, first.Scene),
            new("English", "Chinese", "Home", first.Model, first.TextKind, "social_media")]);
        Check(varied.Positions is null, "Different target, scene, role or alignment was treated as a duplicate.");
    }

    public static void CorrectsWholeSelectionEchoWithoutConcealingFailure()
    {
        CorrectsOnlyProtectedFailures();
        foreach (var repeatEcho in new[] { true, false })
        {
            using var handler = new ScriptedHandler((call, payload, _) =>
            {
                using var json = JsonDocument.Parse(payload);
                var messages = json.RootElement.GetProperty("messages");
                var system = messages[0].GetProperty("content").GetString()!;
                var prompt = messages[1].GetProperty("content").GetString()!;
                Check(system.Contains("previous answer", StringComparison.Ordinal) == (call > 1)
                    && !prompt.Contains("previous answer", StringComparison.Ordinal),
                    "A correction must be trusted system text, separate from the untrusted OCR payload.");
                return Task.FromResult(Response(call == 1 || repeatEcho ? "{\"b0\":\"Home\"}" : "{\"b0\":\"主页\"}"));
            });
            var provider = new DeepSeekTranslationProvider(new Vault(), handler);
            var result = provider.TranslateAsync(Requests()[0], "alias", CancellationToken.None).GetAwaiter().GetResult();
            Check(handler.Calls == 2 && result.IsSuccess != repeatEcho && result.CostEstimate?.RequestCount == 2,
                "The corrected single region must be bounded, accounted for and revalidated.");
            if (repeatEcho)
                Check(!result.IsSuccess && TranslationStatusText.CountProviderFailures([result]).ContainsKey("source-unchanged"),
                    "The diagnostic must distinguish a second echo from transport failure.");
        }
    }

    private static void CorrectsOnlyProtectedFailures()
    {
        var request = new TranslationRequest("English","Chinese","Open {PLACE} now", DeepSeekModels.Flash,
            TranslationTextKind.UiControl, "screen_capture", "fixture hint for protected item");
        using var handler = new ScriptedHandler((call, payload, _) =>
        {
            using var json = JsonDocument.Parse(payload);
            var messages = json.RootElement.GetProperty("messages");
            var system = messages[0].GetProperty("content").GetString()!;
            Check(!system.Contains("fixture hint") && !system.Contains("{PLACE}"), "User data reached the system instructions");
            if (call == 1) return Task.FromResult(Response("{\"b0\":\"主页\",\"b1\":\"现在打开\"}"));
            Check(PromptIds(payload).SequenceEqual(["b1"]) && system.Contains("changed a protected literal", StringComparison.Ordinal),
                "Did not focus the protected-content retry");
            using var prompt = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
            var text = prompt.RootElement.GetProperty("b1").GetProperty("text").GetString()!;
            var placeholder = text[text.IndexOf("[[", StringComparison.Ordinal)..(text.IndexOf("]]", StringComparison.Ordinal)+2)];
            return Task.FromResult(Response(JsonSerializer.Serialize(new { b1 = "现在打开" + placeholder })));
        });
        var provider = new DeepSeekTranslationProvider(new Vault(), handler);
        var result = provider.TranslateBlocksAsync([Requests()[0],request], "alias", default).GetAwaiter().GetResult();
        Check(handler.Calls == 2 && result[0].Text == "主页" && result[1].Text == "现在打开{PLACE}",
            "Protected retry changed the successful block or literal");
        var reasons = ClipRay.App.Diagnostics.TranslationRunClassifier.LayoutReasons(
            [new(1, "unsafe-background"), new(1,"unsafe-background"), new(2,"fixture-private-value")]);
        Check(reasons is { Count: 2 } && reasons["unsafe-background"] == 1 && reasons["other"] == 1,
            "Layout counters leaked free text or counted a duplicate region twice");
    }

    public static void FocusedRetryDeadlinePreservesCompletedBlocks() =>
        DeadlinePreservesCompletedBlocks(split: false);

    public static void RecursiveSplitDeadlinePreservesCompletedBlocks() =>
        DeadlinePreservesCompletedBlocks(split: true);

    private static void DeadlinePreservesCompletedBlocks(bool split)
    {
        using var handler = new ScriptedHandler(async (call, _, token) =>
        {
            if (split && call == 1) return Response("broken-json");
            if (call == (split ? 2 : 1))
                return Response(split ? "{\"b0\":\"主页\"}" : "{\"b0\":\"主页\",\"b1\":\"Explore\"}");
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new Exception("The held transport must be cancelled by the deadline.");
        });
        var vault = new Vault();
        var provider = new DeepSeekTranslationProvider(vault, handler);
        var recorded = new List<DeepSeekCostEstimate?>();
        var results = VisualTranslationExecutionPolicy.ExecuteCloudAsync(Requests(), vault, provider,
            recorded.Add, CancellationToken.None, TimeSpan.FromMilliseconds(500)).GetAwaiter().GetResult();
        Check(results.Count == 2 && results[0].IsSuccess && results[0].Text == "主页",
            "A later deadline discarded a validated completed sibling.");
        Check(!results[1].IsSuccess && results[1].Text.Length == 0
            && results[1].Status.Contains("timed out", StringComparison.Ordinal),
            "The unfinished sibling must remain a timeout failure.");
        Check(handler.Calls == (split ? 3 : 2), "The recovery path dispatched unexpected paid retries.");
        Check(recorded.Count == 1 && recorded[0]?.RequestCount == (split ? 2 : 1),
            "Completed response usage was lost or recorded more than once after the deadline.");
    }

    public static void ExplicitCallerCancellationDiscardsCompletedBlocks()
    {
        foreach (var split in new[] { false, true })
        {
            using var caller = new CancellationTokenSource();
            using var handler = new ScriptedHandler(async (call, _, token) =>
            {
                if (split && call == 1) return Response("broken-json");
                if (call == (split ? 2 : 1))
                    return Response(split ? "{\"b0\":\"主页\"}" : "{\"b0\":\"主页\",\"b1\":\"Explore\"}");
                caller.Cancel();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new Exception("Caller cancellation must interrupt the held transport.");
            });
            var vault = new Vault();
            var recorded = 0;
            try
            {
                VisualTranslationExecutionPolicy.ExecuteCloudAsync(Requests(), vault,
                    new DeepSeekTranslationProvider(vault, handler), _ => recorded++, caller.Token,
                    TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                Check(recorded == 0, "An explicitly cancelled operation committed a partial snapshot.");
                continue;
            }
            throw new Exception("Caller cancellation returned a stale partial result instead of cancelling.");
        }
    }

    public static void DenseScreenRetainsCompletedRange()
    {
        var inputs = Enumerable.Range(0, 42).Select(i => new TranslationRequest(
            "English", "Chinese", $"Open project {i}", DeepSeekModels.Flash,
            TranslationTextKind.UiControl, "screen_capture")).ToArray();
        static HttpResponseMessage Answer(string[] ids) => Response(
            JsonSerializer.Serialize(ids.ToDictionary(id => id, id => "打开项目" + id[1..])));

        foreach (var timeout in new[] { false, true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new ScriptedHandler(async (_, payload, token) =>
            {
                var ids = PromptIds(payload);
                Check(ids.Length == 21, "Unexpected dense range size.");
                if (ids[0] == "b0")
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(token);
                }
                else
                {
                    await firstEntered.Task.WaitAsync(token);
                    Check(ids[0] == "b21", "The second range lost global IDs.");
                }
                return Answer(ids);
            });
            var provider = new DeepSeekTranslationProvider(new Vault(), handler);
            // Both responses use in-memory content. The second response has
            // completed by the time both tasks yield back to the test.
            var response = provider.TranslateBlocksAsync([.. inputs, inputs[21]], "fake", default, deadline.Token);
            Check(handler.Calls == 2 && !response.IsCompleted, "Large screenshot requests were serialized.");
            if (timeout) deadline.Cancel(); else releaseFirst.TrySetResult();
            var result = response.GetAwaiter().GetResult();
            Check(result.Count == 43 && result[42] == result[21], "A duplicate label lost its position.");
            for (var i = 0; i < inputs.Length; i++)
                Check(timeout && i < 21 ? !result[i].IsSuccess :
                    result[i].IsSuccess && result[i].Text == "打开项目" + i, "Range settlement lost a result.");
            Check(result[21].CostEstimate?.RequestCount == (timeout ? 1 : 2), "Usage was lost or counted twice.");
        }
        using var small = new ScriptedHandler((_, payload, _) => Task.FromResult(Answer(PromptIds(payload))));
        var one = new DeepSeekTranslationProvider(new Vault(), small)
            .TranslateBlocksAsync(inputs[..39], "fake", default).GetAwaiter().GetResult();
        Check(small.Calls == 1 && one.All(r => r.IsSuccess), "An ordinary page paid for multiple ranges.");

        static TranslationRequest Long(int i, string scene = "screen_capture") => new(
            "English", "Chinese", $"Review and open all new reports for the pending project {i}",
            DeepSeekModels.Flash, TranslationTextKind.UiControl, scene);
        var longPage = Enumerable.Range(0, 24).Select(i => Long(i)).ToArray();
        using var longHandler = new ScriptedHandler((_, payload, _) => Task.FromResult(Answer(PromptIds(payload))));
        var translated = new DeepSeekTranslationProvider(new Vault(), longHandler)
            .TranslateBlocksAsync(longPage, "fake", default).GetAwaiter().GetResult();
        Check(longHandler.Calls == 2 && translated.Select(r => r.Text).SequenceEqual(
            Enumerable.Range(0, 24).Select(i => "打开项目" + i)), "Two long ranges lost order or coverage.");
        Check(!TranslationBatchCoordinator.ShouldSplitScreen(TranslationBlockContract.Create(longPage[..19]))
            && !TranslationBatchCoordinator.ShouldSplitScreen(TranslationBlockContract.Create(
                Enumerable.Range(0, 41).Select(i => Long(i, "social_media")).ToArray()))
            && !TranslationBatchCoordinator.ShouldSplitScreen(TranslationBlockContract.Create(
                [.. longPage[..14], .. inputs[..14]])), "A short, one-sided or social batch lost its shared context.");

        using var caller = new CancellationTokenSource();
        using var cancelHandler = new ScriptedHandler(async (call, payload, token) =>
        {
            if (call == 1) return Answer(PromptIds(payload));
            caller.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            throw new InvalidOperationException("Cancellation was ignored.");
        });
        try
        {
            new DeepSeekTranslationProvider(new Vault(), cancelHandler)
                .TranslateBlocksAsync(longPage, "fake", caller.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("A canceled screenshot published a completed range.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
    }

    public static void MissingIdRetriesOnlyMissingBlock()
    {
        using var handler = new ScriptedHandler((call, payload, _) =>
        {
            var ids = PromptIds(payload);
            Check(ids.SequenceEqual(call == 1 ? new[] { "b0", "b1" } : new[] { "b1" }),
                "A missing ID caused a completed sibling to be sent and charged again.");
            return Task.FromResult(Response(call == 1 ? "{\"b0\":\"主页\"}" : "{\"b1\":\"探索\"}"));
        });
        var results = new DeepSeekTranslationProvider(new Vault(), handler)
            .TranslateBlocksAsync(Requests(), "fake", CancellationToken.None).GetAwaiter().GetResult();
        Check(results.All(result => result.IsSuccess) && handler.Calls == 2,
            "Focused missing-ID recovery failed or exceeded its single retry.");
    }

    public static void InvalidStructuralResponseCannotBecomeSuccess()
    {
        foreach (var content in new[] { "{\"b0\":\"主页\",\"unknown\":\"探索\"}",
            "{\"b0\":\"主页\",\"b0\":\"探索\"}", "broken-json", "{}" })
        {
            using var handler = new ScriptedHandler((_, _, _) => Task.FromResult(Response(content)));
            var results = new DeepSeekTranslationProvider(new Vault(), handler)
                .TranslateBlocksAsync(Requests(), "fake", CancellationToken.None).GetAwaiter().GetResult();
            Check(results.All(result => !result.IsSuccess), "Invalid or missing IDs fabricated a success.");
            Check(handler.Calls <= TranslationBatchCoordinator.MaximumAttempts,
                "Invalid structure escaped the bounded recovery budget.");
        }
    }

    public static void RecoversFiveRegionShotAfterTransientConnectionFailure()
    {
        using var policy = new ModelNetworkAccessPolicy();
        policy.EnableDeepSeek();
        var vault = new Vault();
        var dispatched = new List<bool>();
        var postedIds = new List<string[]>();
        using var handler = new ScriptedHandler((call, payload, _) =>
        {
            postedIds.Add(PromptIds(payload));
            return call == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException(
                    HttpRequestError.ConnectionError, "simulated interrupted connection"))
                : Task.FromResult(Response(
                    """{"b4":"设置","b2":"消息","b0":"主页","b3":"通知","b1":"探索"}"""));
        }, request =>
        {
            dispatched.Add(request.Method == HttpMethod.Post
                && request.RequestUri == ModelNetworkAccessPolicy.DeepSeekEndpoint
                && request.Headers.Authorization is { Scheme: "Bearer", Parameter: "local-fake-key" });
        });
        var provider = new DeepSeekTranslationProvider(vault, handler, networkPolicy: policy);
        var recorded = new List<DeepSeekCostEstimate?>();
        var requests = new[] { "Home", "Explore", "Messages", "Notifications", "Settings" }
            .Select(text => new TranslationRequest("English", "Chinese", text, DeepSeekModels.Flash,
                TranslationTextKind.UiControl, "screen_capture")).ToArray();

        var results = VisualTranslationExecutionPolicy.ExecuteCloudAsync(requests, vault, provider,
            recorded.Add, CancellationToken.None).GetAwaiter().GetResult();

        string[] ids = ["b0", "b1", "b2", "b3", "b4"];
        Check(handler.Calls == 2 && dispatched.SequenceEqual([true, true]),
            "A transient screenshot connection failure must retry once through the authorized endpoint.");
        Check(postedIds.All(batch => batch.SequenceEqual(ids)), "Retry changed or lost a requested region.");
        Check(results.All(result => result.IsSuccess)
            && results.Select(result => result.Text).SequenceEqual(["主页", "探索", "消息", "通知", "设置"]),
            "The connection retry lost a translation or returned it in response order.");
        Check(recorded.Single()?.RequestCount == 1, "One provider usage receipt was expected.");
    }

    public static void BoundsTransportRetryAndExcludesLiveAndPermanentFailures()
    {
        using var policy = new ModelNetworkAccessPolicy();
        policy.EnableDeepSeek();
        var vault = new Vault();
        var cases = new (HttpRequestError Error, bool Defer, int ExpectedCalls)[]
        {
            (HttpRequestError.ConnectionError, false, 2),
            (HttpRequestError.ConnectionError, true, 1),
            (HttpRequestError.SecureConnectionError, false, 1),
            (HttpRequestError.Unknown, false, 1),
        };

        foreach (var item in cases)
        {
            using var handler = new ScriptedHandler((_, _, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException(item.Error, "simulated network failure")));
            var provider = new DeepSeekTranslationProvider(vault, handler, deferVisualPartialRetries: item.Defer,
                networkPolicy: policy);

            var results = VisualTranslationExecutionPolicy.ExecuteCloudAsync(Requests(), vault, provider,
                null, CancellationToken.None).GetAwaiter().GetResult();

            Check(handler.Calls == item.ExpectedCalls, $"Wrong retry count for {item.Error}, live={item.Defer}.");
            Check(results.Count == Requests().Length && results.All(result => !result.IsSuccess
                && result.Text.Length == 0 && result.Status == "network-failed"),
                "A terminal network failure must retain each original region's failure.");
        }

        using var mixedHandler = new ScriptedHandler((_, _, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                HttpRequestError.ConnectionError, "simulated network failure")));
        var mixedProvider = new DeepSeekTranslationProvider(vault, mixedHandler, networkPolicy: policy);
        TranslationRequest[] mixedRequests = [.. Requests(), new("English", "Chinese", "1234",
            DeepSeekModels.Flash, TranslationTextKind.BrandOrIdentifier, "screen_capture")];
        var mixed = VisualTranslationExecutionPolicy.ExecuteCloudAsync(mixedRequests, vault, mixedProvider,
            null, CancellationToken.None).GetAwaiter().GetResult();
        Check(mixedHandler.Calls == 2 && mixed[^1].IsSuccess && mixed.Take(mixed.Count - 1).All(result => !result.IsSuccess),
            "A preserved source region made a terminal transport failure enter focused retry.");

        using var redirect = new ScriptedHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://example.invalid/redirect") }
        }));
        var redirectedProvider = new DeepSeekTranslationProvider(vault, redirect, networkPolicy: policy);
        var redirected = VisualTranslationExecutionPolicy.ExecuteCloudAsync(Requests(), vault, redirectedProvider,
            null, CancellationToken.None).GetAwaiter().GetResult();
        Check(redirect.Calls == 1 && redirected.All(result => !result.IsSuccess),
            "The transient network policy retried or followed an unauthorized redirect.");
    }

    public static void CallerCancellationPreventsNetworkRedispatch()
    {
        using var policy = new ModelNetworkAccessPolicy();
        policy.EnableDeepSeek();
        using var caller = new CancellationTokenSource();
        var vault = new Vault();
        using var handler = new ScriptedHandler((_, _, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(
                HttpRequestError.ConnectionError, "simulated interrupted connection")));
        using var trace = TranslationWireTrace.Push((kind, _) =>
        {
            if (kind == "provider_failure") caller.Cancel();
        });
        var provider = new DeepSeekTranslationProvider(vault, handler, networkPolicy: policy);
        try
        {
            VisualTranslationExecutionPolicy.ExecuteCloudAsync(Requests(), vault, provider,
                null, caller.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            Check(handler.Calls == 1, "Caller cancellation allowed a second cloud request.");
            return;
        }

        throw new Exception("Caller cancellation was converted into a screenshot translation result.");
    }

    public static void LateCallerCancellationStillCancelsOperation()
    {
        using var caller = new CancellationTokenSource();
        using var handler = new ScriptedHandler((_, _, _) =>
        {
            caller.Cancel();
            return Task.FromResult(Response("{\"b0\":\"主页\",\"b1\":\"探索\"}"));
        });
        try
        {
            new DeepSeekTranslationProvider(new Vault(), handler)
                .TranslateBlocksAsync(Requests(), "fake", caller.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { return; }
        throw new Exception("A transport completing after caller cancellation published its result.");
    }

    private static TranslationRequest[] Requests() =>
    [
        new("English", "Chinese", "Home", DeepSeekModels.Flash, TranslationTextKind.UiControl, "screen_capture"),
        new("English", "Chinese", "Explore", DeepSeekModels.Flash, TranslationTextKind.UiControl, "screen_capture"),
    ];

    private static HttpResponseMessage Response(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 10, completion_tokens = 5 },
        }), Encoding.UTF8, "application/json"),
    };

    private static string[] PromptIds(string payload)
    {
        using var envelope = JsonDocument.Parse(payload);
        using var prompt = JsonDocument.Parse(envelope.RootElement.GetProperty("messages")[1]
            .GetProperty("content").GetString()!);
        return prompt.RootElement.EnumerateObject().Select(item => item.Name).ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class ScriptedHandler(
        Func<int, string, CancellationToken, Task<HttpResponseMessage>> send,
        Action<HttpRequestMessage>? observe = null)
        : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            observe?.Invoke(request);
            var payload = await request.Content!.ReadAsStringAsync(token);
            return await send(Interlocked.Increment(ref _calls), payload, token);
        }
    }

    private sealed class Vault : ICredentialVault
    {
        public void Save(string name, string provider, string value) => throw new NotSupportedException();
        public IReadOnlyList<CredentialMetadata> List() => [];
        public void Delete(string name) => throw new NotSupportedException();
        public string? GetForUse(string name) => "local-fake-key";
    }
}
