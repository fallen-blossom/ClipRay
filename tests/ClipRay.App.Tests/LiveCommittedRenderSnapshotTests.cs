using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

public static class LiveCommittedRenderSnapshotTests
{
    public static void Run()
    {
        CorrectedTranslationAndFitReplaceTheCommittedVersion();
        ExactPixelsStabilizeAnAnchorWithoutLearningOtherNodes();
        QuarantinedItemsCannotRemainTypographyAnchors();
        CropOffsetsErasureAndSceneEvidenceTogether();
        WitnessAndCommitProtectTheFullRenderedFootprint();
        AppearanceRefreshKeepsCommittedGeometryAndTypography();
        SessionReplansInvalidatedPlacementWithoutRetranslating();
        Console.WriteLine("LIVE_COMMITTED_RENDER_SNAPSHOT_TESTS_PASSED");
    }

    private static void SessionReplansInvalidatedPlacementWithoutRetranslating()
    {
        RunPlacementRecovery(unsafePlacement: false, stopDuringRecovery: false);
        RunPlacementRecovery(unsafePlacement: true, stopDuringRecovery: false);
        RunPlacementRecovery(unsafePlacement: false, stopDuringRecovery: true);
    }

    private static void RunPlacementRecovery(bool unsafePlacement, bool stopDuringRecovery)
    {
        const string original = "Save changes to this project.";
        const string siblingSource = "Keep this paragraph.";
        var translated = unsafePlacement ? "请确认是否保存当前项目中尚未保存的全部更改。" : "请确认保存当前项目全部更改。";
        using var before = new Bitmap(680, 260, PixelFormat.Format32bppArgb);
        var bounds = new PixelRect(20, 20, 270, 28);
        var siblingBounds = new PixelRect(360, 180, 260, 28);
        using (var graphics = Graphics.FromImage(before))
        using (var font = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString(original, font, Brushes.Black, 20, 20, StringFormat.GenericTypographic);
            graphics.DrawString(siblingSource, font, Brushes.Black, 360, 180, StringFormat.GenericTypographic);
        }
        using var after = new Bitmap(before);
        var graphic = new Rectangle((int)bounds.Left + 8, (int)bounds.Bottom + 3, 12, 8);
        using (var graphics = Graphics.FromImage(after)) graphics.FillRectangle(Brushes.Blue, graphic);
        OcrTextBlock Block(string text, PixelRect area) => new(text, area, [new(text, area)])
        { SelectionBounds = new(0, 0, before.Width, before.Height) };
        var firstBlock = Block(original, bounds);
        var siblingBlock = Block(siblingSource, siblingBounds);
        OcrTextBlock[] blocks = [firstBlock, siblingBlock];
        VisualTextRegion[] regions =
        [
            new("paragraph", original, [firstBlock], bounds, VisualTextRole.Body, VisualStructureConfidence.High),
            new("sibling", siblingSource, [siblingBlock], siblingBounds, VisualTextRole.Body, VisualStructureConfidence.High),
        ];
        var pipelineCalls = 0;
        var providerCalls = 0;
        var changed = 0;
        var stopRequested = 0;
        var lateFrames = 0;
        var semanticTextChanges = 0;
        var recoveryDecisions = 0;
        var unsafeObservations = 0;
        var unsafeSettled = 0;
        var sawWithdrawal = false;
        var sawRecovered = false;
        string? problem = null;
        InPlaceLayoutItem? firstSibling = null;
        LiveTranslationFrameReadyEventArgs? recoveredFrame = null;
        LiveTranslationSession? session = null;
        var cache = new LiveTranslationRequestCache((route, requests, _) =>
        {
            Interlocked.Increment(ref providerCalls);
            return Task.FromResult(new TranslationBatchOutcome(requests.Select(request =>
                new TranslationResult(true, request.OcrText == original ? translated : "保留这一段。", "machine-completed")).ToArray(),
                new(route, 0, 0, 0)));
        });
        session = new LiveTranslationSession(new(0, 0, before.Width, before.Height), _ =>
        {
            if (Volatile.Read(ref unsafeSettled) != 0 && Interlocked.Increment(ref unsafeObservations) >= 50)
            {
                Interlocked.Exchange(ref stopRequested, 1);
                session!.Stop();
            }
            return new Bitmap(Volatile.Read(ref changed) == 0 ? before : after);
        }, async (bitmap, token) =>
        {
            var call = Interlocked.Increment(ref pipelineCalls);
            var translation = await cache.TranslateAsync(TranslationRouteKind.Machine,
                regions.Select(region => new TranslationRequest("en", "zh", region.SourceText,
                    textKind: TranslationTextKind.Body)).ToArray(), token);
            if (call == 2 && stopDuringRecovery)
            {
                Interlocked.Exchange(ref stopRequested, 1);
                session!.Stop();
                // A completed stale worker must not publish after Stop even if
                // this controlled layout delegate finishes despite cancellation.
                await Task.Delay(60, CancellationToken.None);
            }
            var plan = InPlaceLayoutService.BuildRegionPlan(bitmap, regions, translation.Results);
            var complete = plan.Items.Count == regions.Length;
            return LiveTranslationFrame.FromOutcome(TranslationRouteKind.Machine,
                new(complete, complete ? TranslationPipelineStage.None : TranslationPipelineStage.Layout,
                    complete ? "completed" : "layout-incomplete", blocks, regions, translation.Results,
                    plan.Items, plan.Rejections));
        }, TranslationRouteKind.Machine,
            delay: (duration, token) => Task.Delay(TimeSpan.FromMilliseconds(Math.Min(10, duration.TotalMilliseconds)), token),
            validateLayoutRegions: true,
            verifySource: (_, _) => Task.FromResult(new OcrRecognitionResult(true, blocks, "controlled")),
            scheduleRegions: true);
        using (session)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            session.CaptureDecision += (_, decision) =>
            {
                if (decision.Kind == "semantic_text_changed") Interlocked.Increment(ref semanticTextChanges);
                if (decision.Kind == "layout_revalidation_retry") Interlocked.Increment(ref recoveryDecisions);
            };
            session.FrameReady += (_, args) =>
            {
                if (Volatile.Read(ref stopRequested) != 0) Interlocked.Increment(ref lateFrames);
                var paragraph = args.Frame.LayoutItems.FirstOrDefault(item => item.SourceRegion?.SourceText == original);
                var sibling = args.Frame.LayoutItems.FirstOrDefault(item => item.SourceRegion?.SourceText == siblingSource);
                if (Volatile.Read(ref changed) == 0)
                {
                    if (args.Frame.ResultState != LiveTranslationViewportResultState.Ready || paragraph is null
                        || paragraph.Bounds.Height <= bounds.Height || sibling is null)
                    {
                        problem = "Session placement fixture did not start with two Ready items and expanded text: "
                            + System.Text.Json.JsonSerializer.Serialize(new { args.Frame.ResultState, args.Frame.Status,
                                args.Frame.ErrorCategory, args.Frame.RejectedLayoutCount,
                                Items = args.Frame.LayoutItems.Select(item => new { item.Bounds, item.SourceStyle, item.TextLayout }) });
                        session.Stop();
                        return;
                    }
                    firstSibling = sibling;
                    Interlocked.Exchange(ref changed, 1);
                    return;
                }
                if (sibling is null || sibling.Bounds != firstSibling!.Bounds || sibling.Text != firstSibling.Text
                    || sibling.TextLayout!.FontSizePixels != firstSibling.TextLayout!.FontSizePixels)
                    problem ??= "Appearance recovery removed or destabilized an unchanged sibling.";
                if (paragraph is null) sawWithdrawal = true;
                if (pipelineCalls < 2) return;
                if (unsafePlacement && paragraph is null)
                {
                    Interlocked.Exchange(ref unsafeSettled, 1);
                    return;
                }
                if (paragraph is not null && paragraph.Bounds == bounds)
                {
                    sawRecovered = true;
                    recoveredFrame = args;
                    Interlocked.Exchange(ref stopRequested, 1);
                    session.Stop();
                }
            };
            session.StartAsync(timeout.Token).GetAwaiter().GetResult();
            Require(!timeout.IsCancellationRequested, $"Layout recovery session timed out: pipeline={pipelineCalls}, error={session.LastErrorCategory}.");
            Require(problem is null, problem ?? "");
            Require(pipelineCalls == 2 && providerCalls == 1 && recoveryDecisions == 1 && semanticTextChanges == 0,
                $"Same-text placement recovery did not re-enter the planner once with cached translation: pipeline={pipelineCalls}, provider={providerCalls}, recovery={recoveryDecisions}, changedText={semanticTextChanges}.");
            Require(sawWithdrawal && lateFrames == 0, "Unsafe old placement survived, or a frame arrived after Stop.");
            if (unsafePlacement)
                Require(unsafeObservations >= 50 && !sawRecovered,
                    "The same unsafe source version was not observed long enough to detect a repeated planner retry.");
            else if (!stopDuringRecovery)
                Require(sawRecovered && recoveredFrame is not null && !session.CanPresent(recoveredFrame),
                    "The current planner did not restore the placement, or Stop left its frame eligible.");
            else
                Require(!sawRecovered, "A recovery worker completed after Stop and republished its layout.");
        }
    }

    private static void CorrectedTranslationAndFitReplaceTheCommittedVersion()
    {
        var first = Item(new(10, 10, 300, 50), text: "旧译文");
        var cache = Cache(first);
        var corrected = first with
        {
            Text = "修正后的译文",
            TextAlignments = [new(0, first.SourceRegion!.SourceText.Length, 0, 6)],
        };
        var actual = cache.Update(Frame(corrected), [Viewport], [first]).LayoutItems.Single();
        Require(actual.Text == corrected.Text && actual.TextAlignments.SequenceEqual(corrected.TextAlignments),
            "An exactly witnessed source must not overwrite a corrected translation or its target offsets.");

        var badFit = first with { TextLayout = first.TextLayout! with { FontSizePixels = 12, LineHeightPixels = 15 } };
        cache = Cache(badFit);
        actual = cache.Update(Frame(first), [Viewport], [badFit]).LayoutItems.Single();
        Require(actual.TextLayout!.FontSizePixels == 20 && actual.TextLayout.LineHeightPixels == 24,
            "A corrected fit was permanently pinned to the first displayed typography.");

        var correctedPatch = first with { MaskedPatchPng = [2] };
        actual = Cache(first).Update(Frame(correctedPatch), [Viewport], [first]).LayoutItems.Single();
        Require(ReferenceEquals(actual.MaskedPatchPng, correctedPatch.MaskedPatchPng),
            "A current patch correction at unchanged geometry was replaced by the first patch.");
    }

    private static void ExactPixelsStabilizeAnAnchorWithoutLearningOtherNodes()
    {
        var original = Item(new(10, 10, 300, 50));
        var noisy = Item(new(11, 11, 298, 49)) with
        {
            SourceStyle = original.SourceStyle! with { EstimatedFontSizePixels = 19.5 },
            TextLayout = original.TextLayout! with { FontSizePixels = 19.5 },
        };
        var anchored = Cache(original).Update(Frame(noisy), [Viewport], [original]).LayoutItems.Single();
        Require(ReferenceEquals(anchored, original), "Exact pixels did not preserve a complete source/render anchor.");

        var moved = Cache(original).Update(Frame(noisy), [Viewport]).LayoutItems.Single();
        Require(moved.Bounds == noisy.Bounds && ReferenceEquals(moved.MaskedPatchPng, noisy.MaskedPatchPng)
            && ReferenceEquals(moved.TextLayout, noisy.TextLayout),
            "The cache replanned an unverified incoming placement instead of preserving its composer's result.");

        var unrelated = Item(new(10, 120, 300, 50), "A different source paragraph.") with
        {
            SourceStyle = original.SourceStyle! with { EstimatedFontSizePixels = 28, GlyphHeightPixels = 21 },
            TextLayout = original.TextLayout! with { FontSizePixels = 28, LineHeightPixels = 34 },
        };
        var next = Cache(original).Update(Frame(unrelated), [Viewport]).LayoutItems.Single();
        Require(next.TextLayout!.FontSizePixels == 28, "An unrelated node inherited a session-wide font tier.");

        var scrolled = Item(new(10, 200, 300, 50));
        next = Cache(original).Update(Frame(scrolled), [Viewport], []).LayoutItems.Single();
        Require(next.Bounds == scrolled.Bounds, "A source node that scrolled away kept its old position.");

        var duplicate = Item(new(10, 25, 300, 50));
        next = Cache(original, duplicate).Update(Frame(noisy), [Viewport], [original, duplicate]).LayoutItems.Single();
        Require(next.Bounds == noisy.Bounds, "Repeated overlapping content borrowed an ambiguous old source anchor.");
    }

    private static void QuarantinedItemsCannotRemainTypographyAnchors()
    {
        var old = Item(new(10, 10, 300, 50));
        var cache = Cache(old);
        // A commit can discard a candidate for overlap or stale source pixels.
        // The next candidate must not stabilize against that discarded layout.
        cache.Commit([]);
        var next = old with { TextLayout = old.TextLayout! with { FontSizePixels = 19.5 } };
        var actual = cache.Update(Frame(next), [Viewport]).LayoutItems.Single();
        Require(actual.TextLayout!.FontSizePixels == 19.5, "A quarantined layout survived in the committed snapshot.");

        var changedSource = next with
        {
            SourceRegion = next.SourceRegion! with { SourceText = "A changed number is 8." },
            Text = "新数字是8。",
        };
        actual = Cache(old).Update(Frame(changedSource), [Viewport], [old]).LayoutItems.Single();
        Require(actual.Text == changedSource.Text && actual.TextLayout!.FontSizePixels == 19.5,
            "Same-position new content reused the previous source's text or typography.");
    }

    private static void CropOffsetsErasureAndSceneEvidenceTogether()
    {
        var word = new OcrWord("file.txt", new(8, 5, 40, 15))
        { RecognitionWords = [new("file", new(8, 5, 20, 15))] };
        var block = new OcrTextBlock("file.txt", new(8, 5, 40, 15), [word])
        { PrimaryRecognitionWords = [word], SelectionBounds = new(6, 4, 46, 18) };
        var region = new VisualTextRegion("file", block.Text, [block], block.Bounds,
            VisualTextRole.Body, VisualStructureConfidence.High)
        {
            OriginalOcrWords = [word],
            SceneContainer = new("row-0-cell-0", TextSceneContainerKind.RepeatedRow,
                new(2, 2, 100, 24), new(7, 4, 94, 20), 0, 0, [new(2, 4, 4, 15)]),
            SourceSlots = [new("slot-0", block, block.Bounds, false)],
        };
        var item = Item(new(8, 5, 80, 20)) with
        { SourceBlock = block, SourceRegion = region, ErasureBounds = new(6, 4, 46, 18) };
        var shifted = LiveTranslationFrameCoordinates.Offset(Frame(item) with { SourceRegions = [region] }, 100, 200);
        var actual = shifted.LayoutItems.Single();
        var source = actual.SourceRegion!;
        Require(actual.Bounds == new PixelRect(108, 205, 80, 20)
            && actual.ErasureBounds == new PixelRect(106, 204, 46, 18),
            "Crop offset moved text independently from its erasure patch.");
        Require(source.SceneContainer!.Id == "row-0-cell-0"
            && source.SceneContainer.Bounds == new PixelRect(102, 202, 100, 24)
            && source.SceneContainer.TextBounds == new PixelRect(107, 204, 94, 20)
            && source.SceneContainer.ProtectedBounds.Single() == new PixelRect(102, 204, 4, 15),
            "Crop offset lost scene-container identity or left its evidence in crop-local coordinates.");
        var slot = source.SourceSlots.Single();
        Require(slot.Id == "slot-0" && slot.TextBounds == new PixelRect(108, 205, 40, 15)
            && slot.SourceBlock.Bounds == slot.TextBounds
            && slot.SourceBlock.SelectionBounds == new PixelRect(106, 204, 46, 18)
            && slot.SourceBlock.Words.Single().RecognitionWords.Single().Bounds == new PixelRect(108, 205, 20, 15)
            && slot.SourceBlock.PrimaryRecognitionWords.Single().Bounds == new PixelRect(108, 205, 40, 15),
            "Crop offset discarded or failed to move original source-slot OCR geometry.");
    }

    private static void WitnessAndCommitProtectTheFullRenderedFootprint()
    {
        using var bitmap = new Bitmap(400, 100);
        using var changed = new Bitmap(bitmap);
        var snapshot = new LiveTranslationPixelSnapshot(bitmap);
        var item = Item(new(150, 10, 80, 30)) with { ErasureBounds = new(10, 10, 40, 30) };
        var witness = LiveTranslationRegionWitness.Create(snapshot, [item]);
        changed.SetPixel(20, 20, Color.White);
        Require(witness.ExactUnchangedItems(new(changed)).Count == 0,
            "An erasure patch outside the target text bounds had no source-pixel witness.");

        var outside = item with { ErasureBounds = new(-5, 10, 40, 30) };
        var commit = LiveTranslationViewportCommitPolicy.Commit(snapshot, snapshot, [outside.SourceRegion!],
            LiveTranslationRegionWitness.Create(snapshot, [outside]), Frame(outside));
        Require(commit.Witness.Count == 0 && commit.Quarantined.Single().Reason == "out-of-bounds",
            "Viewport commit accepted an out-of-bounds erasure footprint because target text fit.");
    }

    private static void AppearanceRefreshKeepsCommittedGeometryAndTypography()
    {
        using var source = new Bitmap(160, 70);
        using var current = new Bitmap(160, 70);
        Draw(source, Color.Black, Color.Red, Color.White);
        Draw(current, Color.White, Color.Blue, Color.Black);
        var block = new OcrTextBlock("red white", new(20, 15, 90, 25),
            [new("red", new(20, 15, 30, 25)), new("white", new(60, 15, 50, 25))]);
        var region = VisualTextRegionBuilder.Build([block], source).Single();
        var result = new TranslationResult(true, "红白", "machine-completed")
        { TextAlignments = [new(0, 3, 0, 1), new(4, 5, 1, 1)] };
        var committed = InPlaceLayoutService.BuildRegionPlan(source, [region], [result]).Items.Single();
        var refreshed = LiveTranslationRegionWitness.Create(new(source), [committed])
            .RetainForViewportCommit(new(current), static _ => true, [region]);
        Require(refreshed.Count == 1,
            $"An appearance-only theme change discarded its committed item: source={region.Bounds}, "
            + $"target={committed.Bounds}, patch={committed.PatchBounds}, style={committed.SourceStyle}.");
        var actual = refreshed.Items.Single();
        Require(actual.Bounds == committed.Bounds && actual.PatchBounds == committed.PatchBounds
            && actual.TextLayout!.FontSizePixels == committed.TextLayout!.FontSizePixels
            && actual.TextLayout.LineHeightPixels == committed.TextLayout.LineHeightPixels
            && actual.TextLayout.Alignment == committed.TextLayout.Alignment
            && actual.Text == committed.Text && actual.TextAlignments.SequenceEqual(committed.TextAlignments),
            "Appearance refresh regrouped/reflowed a committed layout or split its translation version.");
        Require(actual.ForegroundColor != committed.ForegroundColor
            && !actual.MaskedPatchPng!.AsSpan().SequenceEqual(committed.MaskedPatchPng),
            "A new backing/style frame retained the stale appearance patch.");

        static void Draw(Bitmap bitmap, Color backing, Color first, Color second)
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(backing);
            using var firstBrush = new SolidBrush(first);
            using var secondBrush = new SolidBrush(second);
            graphics.FillRectangle(firstBrush, 23, 20, 10, 10);
            graphics.FillRectangle(secondBrush, 65, 20, 10, 10);
        }
    }

    private static readonly Rectangle Viewport = new(0, 0, 500, 300);
    private static LiveTranslationFrame Frame(params InPlaceLayoutItem[] items) => new("Machine", "completed", items);
    private static LiveTranslationLayoutCache Cache(params InPlaceLayoutItem[] items)
    {
        var cache = new LiveTranslationLayoutCache();
        cache.Commit(items);
        return cache;
    }
    private static InPlaceLayoutItem Item(PixelRect bounds, string source = "A complete source sentence.", string text = "完整译文")
    {
        var block = new OcrTextBlock(source, bounds, []);
        var style = new SourceVisualStyle(Color.White, 15, 24, SourceFontWeight.Normal,
            SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, VisualStyleConfidence.High, 20);
        return new(block, text, bounds, InPlaceBackgroundMode.FlatSampled, Color.Black, Color.White,
            SourceStyle: style, TextLayout: new(true, 20, 24, style.FontWeight, style.FontCategory,
                false, style.Alignment, 0, "Microsoft YaHei UI"), MaskedPatchPng: [1],
            SourceRegion: new("node", source, [block], bounds, VisualTextRole.Body, VisualStructureConfidence.High));
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
