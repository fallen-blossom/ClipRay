using System.Drawing;
using System.Text.RegularExpressions;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation;

public enum VisualTextRole
{
    Body,
    Control,
    Heading,
    Metadata,
    Uncertain,
    IdentityMetadata,
}

public enum VisualStructureConfidence
{
    Low,
    Medium,
    High,
}

public sealed record VisualTextRegion(
    string Id,
    string SourceText,
    IReadOnlyList<OcrTextBlock> Lines,
    PixelRect Bounds,
    VisualTextRole Role,
    VisualStructureConfidence Confidence)
{
    public IReadOnlyList<OcrWord> OriginalOcrWords { get; init; } = Array.Empty<OcrWord>();
    // Raw detector words may include the OCR padding around a selection.
    // Only selected text can supply provider context after a line is split.
    internal string? SelectedParentText { get; init; }
    public bool SharesParentOcrEvidence { get; init; }
    public IReadOnlyList<SourceVisualStyleSpan> SourceStyleSpans { get; init; } = [];
    public TextSceneContainer? SceneContainer { get; init; }
    public IReadOnlyList<TextSceneSourceSlot> SourceSlots { get; init; } = [];
}

public static class VisualTextRegionBuilder
{
    private const double MaterialColorDistance = 72;

    public static IReadOnlyList<VisualTextRegion> Build(IReadOnlyList<OcrTextBlock> blocks) =>
        BuildCore(blocks, null);

    public static IReadOnlyList<VisualTextRegion> Build(IReadOnlyList<OcrTextBlock> blocks, Bitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return BuildCore(blocks, source);
    }

    internal static IReadOnlyList<VisualTextRegion> BuildCore(
        IReadOnlyList<OcrTextBlock> blocks, Bitmap? source,
        InteractiveTranslationWork? work = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        using var measurements = new SourceMeasurementScope();
        // Confirm graphical ownership before text grouping can absorb an icon.
        if (source is not null) blocks = RepeatedRowMarkers.ForTranslation(source, blocks);
        var textBlocks = source is null ? blocks
            : blocks.Where(block => !TextSlotGeometry.IsConcentricGraphic(source, block)
                && !PairedCornerArrowGraphic.IsGraphic(source, block.Bounds)).ToArray();
        var topology = TextSceneTopology.Build(textBlocks, source);
        var flowColumns = new Dictionary<OcrTextBlock, int>(ReferenceEqualityComparer.Instance);
        foreach (var entry in topology.FlowColumns) flowColumns.Add(entry.Key, entry.Value);
        var sceneCells = new Dictionary<OcrTextBlock, TextSceneCell>(ReferenceEqualityComparer.Instance);
        foreach (var cell in topology.Cells) sceneCells.Add(cell.TextBlock, cell);
        var origins = new Dictionary<OcrTextBlock, IReadOnlyList<OcrWord>>(ReferenceEqualityComparer.Instance);
        var sourceBlocks = new Dictionary<OcrTextBlock, OcrTextBlock>(ReferenceEqualityComparer.Instance);
        foreach (var block in blocks) origins[block] = Array.AsReadOnly(
            (block.PrimaryRecognitionWords.Count > 0 ? block.PrimaryRecognitionWords : block.Words).ToArray());
        foreach (var block in blocks) sourceBlocks[block] = TextSceneTopology.Snapshot(block);
        foreach (var cell in topology.Cells)
            origins[cell.TextBlock] = Array.AsReadOnly(cell.SourceSlots.SelectMany(slot =>
                slot.SourceBlock.PrimaryRecognitionWords.Count > 0
                    ? slot.SourceBlock.PrimaryRecognitionWords : slot.SourceBlock.Words).ToArray());
        IEnumerable<OcrTextBlock> Track(OcrTextBlock parent, IEnumerable<OcrTextBlock> children)
        {
            foreach (var child in children)
            {
                origins[child] = origins[parent];
                sourceBlocks[child] = sourceBlocks[parent];
                if (flowColumns.TryGetValue(parent, out var column)) flowColumns[child] = column;
                yield return child;
            }
        }
        var ordered = topology.UnstructuredBlocks
            .SelectMany(block => Track(block, [source is null ? block : TextSlotGeometry.Refine(source, block, blocks)]))
            .SelectMany(block => Track(block, RemoveLeadingDecorativeGlyph(block)))
            .SelectMany(block => Track(block, source is null
                ? [block]
                : [TrimLeadingSeparatedDecoration(source, block)]))
            .SelectMany(block => Track(block, SplitDistantControlLabels(block)))
            .SelectMany(block => Track(block, [source is null
                ? block
                : TrimTrailingColoredDecoration(source, block, blocks)]))
            .SelectMany(block => Track(block, SplitTranslationLinkPrefix(block)))
            .SelectMany(block => Track(block, SplitInlineIdentityBadge(block)))
            .Concat(topology.Cells.Select(cell => cell.TextBlock))
            .Where(static block => !string.IsNullOrWhiteSpace(block.Text) && !block.Bounds.IsEmpty)
            .OrderBy(static block => block.Bounds.Top)
            .ThenBy(static block => block.Bounds.Left)
            .ToArray();
        if (ordered.Length == 0) return [];

        // A physically separated leading graphic plus repeated labels proves a
        // navigation/list gutter. Aligned short text alone proves no container.
        if (source is not null)
            foreach (var block in ordered.Where(block => !sceneCells.ContainsKey(block)))
                if (TextSlotGeometry.TryRepeatedLabelContainer(source, sourceBlocks[block].Bounds,
                    block, ordered, out var container))
                    sceneCells[block] = new(block, container,
                        [new($"slot-{container.Id}", sourceBlocks[block], block.Bounds, false)]);

        var identityNames = ordered.Where(name => !sceneCells.ContainsKey(name)
            && IsAdjacentDisplayName(name, ordered)).ToHashSet();
        var medianHeight = Median(ordered.Select(block => block.Bounds.Height));
        var isolated = ordered.Where(block => sceneCells.ContainsKey(block) || identityNames.Contains(block)
            || block.WhitespaceRepair == OcrNativeWhitespaceRepair.FieldBoundaryEvidence
            || IsMetadata(block, medianHeight) || !block.Text.Any(char.IsLetterOrDigit)
            || IsTranslationLink(block.Text) || IsHashtag(block.Text)).ToHashSet();
        var lineAppearances = new Dictionary<OcrTextBlock, (SourceVisualStyle Style, Color Backing)>(
            ReferenceEqualityComparer.Instance);
        var groups = ScreenParagraphSegmenter.Group(ordered, flowColumns, isolated, source, lineAppearances);
        // A role informs translation. It never grants ownership of a wider
        // slot or permission to erase pixels outside the proven source cell.
        bool IsSidebarLabel(OcrTextBlock label) =>
            VisualTranslationRequestFactory.IsKnownUiLabel(label.Text)
            && groups.Any(group => group.Count > 1 && group.Any(line =>
                line.Bounds.Top < label.Bounds.Bottom && line.Bounds.Bottom > label.Bounds.Top
                && Math.Max(line.Bounds.Left - label.Bounds.Right, label.Bounds.Left - line.Bounds.Right)
                    >= 2 * medianHeight));
        var scoped = blocks.Any(static block => block.SelectionBounds.HasValue);
        string SelectedContext(IReadOnlyList<OcrTextBlock> lines) => string.Join(" ", lines
            .SelectMany(line => sceneCells.TryGetValue(line, out var cell)
                ? cell.SourceSlots.Select(static slot => slot.SourceBlock)
                : Enumerable.Repeat(sourceBlocks[line], 1))
            .Distinct().Select(static parent => parent.Text));
        var sorted = groups
            .OrderBy(static group => group.Min(static line => line.Bounds.Top))
            .ThenBy(static group => group.Min(static line => line.Bounds.Left)).ToArray();
        var measured = source is null ? null : MeasureGroups(source, sorted, ordered, lineAppearances, work, token);
        return sorted.Select((group, index) => CreateRegion(index, group, medianHeight, identityNames.Contains(group[0])
                ? VisualTextRole.IdentityMetadata
                : group.Count == 1 && (IsTranslationLink(group[0].Text) || IsSidebarLabel(group[0]))
                    ? VisualTextRole.Control : null) with
                {
                    SelectedParentText = scoped ? SelectedContext(group) : null,
                    OriginalOcrWords = Array.AsReadOnly(group.SelectMany(line => origins[line]).Distinct().ToArray()),
                    SourceStyleSpans = source is null ? []
                        : measured?[index] ?? EstimateStyleSpans(source, group, ordered, lineAppearances),
                    SceneContainer = sceneCells.TryGetValue(group[0], out var cell) ? cell.Container : null,
                    SourceSlots = sceneCells.TryGetValue(group[0], out var sourceCell) ? sourceCell.SourceSlots
                        : Array.AsReadOnly(group.Select((line, slotIndex) => new TextSceneSourceSlot(
                            $"s{index}-{slotIndex}", sourceBlocks[line], line.Bounds, false)).ToArray()),
                })
            .ToArray();
    }

    // Only an interactive screenshot owns a burst of workers. GDI+ Bitmap,
    // WPF shapes and the measurement caches must not be used concurrently.
    // Clone before dispatch and join before returning to the source owner.
    private static IReadOnlyList<SourceVisualStyleSpan>[]? MeasureGroups(Bitmap source,
        IReadOnlyList<OcrTextBlock>[] groups, IReadOnlyList<OcrTextBlock> ordered,
        IReadOnlyDictionary<OcrTextBlock, (SourceVisualStyle Style, Color Backing)> appearances,
        InteractiveTranslationWork? work, CancellationToken token)
    {
        if (work is null || Environment.ProcessorCount < 12 || groups.Length < 12
            || ordered.Sum(line => line.Words.Count) < 64 || Image.GetPixelFormatSize(source.PixelFormat) != 32)
            return null;
        const int copyLimit = 32 * 1024 * 1024;
        var allowed = copyLimit / (4L * source.Width * source.Height);
        if (allowed == 0) return null;
        var memory = GC.GetGCMemoryInfo();
        if (memory.HighMemoryLoadThresholdBytes > 0
            && memory.MemoryLoadBytes + copyLimit >= memory.HighMemoryLoadThresholdBytes) return null;

        var spans = new IReadOnlyList<SourceVisualStyleSpan>[groups.Length];
        var copies = new Bitmap[1 + (int)Math.Min(3, allowed)];
        copies[0] = source;
        try
        {
            try
            {
                for (var i = 1; i < copies.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    copies[i] = source.Clone(new Rectangle(0, 0, source.Width, source.Height), source.PixelFormat);
                }
            }
            catch (Exception error) when (error is OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
            {
                return null; // Fall back to the original single-image path.
            }

            var next = -1;
            Parallel.For(0, copies.Length, new ParallelOptions { CancellationToken = token }, worker =>
            {
                using var boost = work.EnterCompute();
                using var cache = new SourceMeasurementScope();
                int index;
                while ((index = Interlocked.Increment(ref next)) < groups.Length)
                {
                    token.ThrowIfCancellationRequested();
                    spans[index] = EstimateStyleSpans(copies[worker], groups[index], ordered, appearances);
                }
            });
            return spans;
        }
        finally
        {
            for (var i = 1; i < copies.Length; i++) copies[i]?.Dispose();
        }
    }

    internal static IReadOnlyList<SourceVisualStyleSpan> EstimateStyleSpans(
        Bitmap source, IReadOnlyList<OcrTextBlock> lines, IReadOnlyList<OcrTextBlock> siblings,
        IReadOnlyDictionary<OcrTextBlock, (SourceVisualStyle Style, Color Backing)>? lineAppearances = null)
    {
        var spans = new List<SourceVisualStyleSpan>();
        var unresolvedGeometry = false;
        var offset = 0;
        foreach (var line in lines.OrderBy(static line => line.Bounds.Top).ThenBy(static line => line.Bounds.Left))
        {
            var backing = SampleBacking(source, line.Bounds);
            // The segmenter and span analysis sample backing differently.
            // Both estimate the same line against the same siblings when their
            // independently sampled colors agree.
            var lineStyle = lineAppearances?.TryGetValue(line, out var appearance) == true
                && appearance.Backing.ToArgb() == backing.ToArgb()
                ? appearance.Style : SourceVisualStyleEstimator.EstimatePhysicalLine(source, line, siblings, backing);
            // Only real OCR word geometry is usable evidence. Synthetic rectangles
            // proportional to text length cannot identify a source color boundary.
            var words = line.Words.Count > 0 ? line.Words : [new OcrWord(line.Text, line.Bounds)];
            var lineInk = new SourceVisualStyleEstimator.WordInkSampler(source);
            var firstSpan = spans.Count;
            List<int>? nativePieces = null;
            var cursor = 0;
            foreach (var word in words.OrderBy(static word => word.Bounds.Left))
            {
                var text = word.Text.Trim();
                if (text.Length == 0 || word.Bounds.IsEmpty) continue;
                var start = line.Text.IndexOf(text, cursor, StringComparison.Ordinal);
                if (start < 0) continue;
                cursor = start + text.Length;
                var wordBlock = new OcrTextBlock(text, word.Bounds, [word]);
                var wordBacking = SampleBacking(source, word.Bounds);
                var style = SourceVisualStyleEstimator.EstimateWordStyle(source, wordBlock, siblings, wordBacking, line, lineInk, lineStyle.Alignment);
                // Local spans carry emphasis relative to the physical line,
                // not another independent absolute font-size measurement. A
                // real large/small run requires material ink-height evidence.
                var distinctSize = style.GlyphHeightPixels > lineStyle.GlyphHeightPixels * 1.3
                    || style.GlyphHeightPixels < lineStyle.GlyphHeightPixels * .55;
                style = style with
                {
                    EstimatedFontSizePixels = distinctSize ? style.EstimatedFontSizePixels : lineStyle.EstimatedFontSizePixels,
                    LineHeightPixels = lineStyle.LineHeightPixels,
                    FontCategory = lineStyle.FontCategory,
                    // Adjacent density classes on individual words are raster
                    // uncertainty. Only a clear normal/bold contrast is a delta.
                    FontWeight = Math.Abs((int)style.FontWeight - (int)lineStyle.FontWeight) > 1
                        ? style.FontWeight : lineStyle.FontWeight,
                    Alignment = lineStyle.Alignment,
                };
                // Preserve local italics only with independent, consistent
                // multi-glyph stem evidence. A single asymmetric word silhouette
                // or whole-box PCA cannot certify italic or rotated text.
                if (words.Count == 1 && (OcrStyleGeometryRefiner.HasMaterialInkColors(source, word.Bounds)
                    || OcrStyleGeometryRefiner.HasEnoughLatinText(text)
                        && OcrStyleGeometryRefiner.HasMaterialInkHeightVariation(source, word.Bounds)))
                {
                    style = style with { Confidence = VisualStyleConfidence.Low };
                    unresolvedGeometry = true;
                }
                if (text.Length == 1 && word.Evidence?.Script is "cjk" or "korean" && text[0] >= '\u3000')
                    (nativePieces ??= []).Add(spans.Count);
                spans.Add(new(offset + start, text.Length, text, word.Bounds, style));
            }
            if (nativePieces is not null)
            {
                // Native CTC boxes are often individual glyphs. A long vowel
                // mark has little vertical ink and a dense ideograph can look
                // bold. Require a neighboring run to support a scale/weight
                // change. A real local color or an italic run remains intact.
                foreach (var index in nativePieces)
                {
                    var span = spans[index];
                    var before = index > firstSpan ? spans[index - 1].Style : lineStyle;
                    var after = index + 1 < spans.Count ? spans[index + 1].Style : lineStyle;
                    var own = span.Style;
                    var weight = before.FontWeight == own.FontWeight || after.FontWeight == own.FontWeight
                        ? own.FontWeight : lineStyle.FontWeight;
                    bool SupportsSize(SourceVisualStyle other) => own.EstimatedFontSizePixels is { } size
                        && other.EstimatedFontSizePixels is { } peer
                        && Math.Max(size, peer) <= Math.Min(size, peer) * 1.2;
                    spans[index] = span with { Style = own with
                    {
                        FontWeight = weight,
                        EstimatedFontSizePixels = SupportsSize(before) || SupportsSize(after)
                            ? own.EstimatedFontSizePixels : lineStyle.EstimatedFontSizePixels,
                    }};
                }
            }
            offset += line.Text.Length + 1;
        }
        if (spans.Count == 0) return [];
        // Ordinary uniform text is already handled by the region's base style.
        // Do not ask a model to align every word or add uncertainty to that path.
        if (!unresolvedGeometry && spans.All(span => SameSpanStyle(spans[0], span))) return [];
        var sourceText = string.Join('\n', lines.OrderBy(static line => line.Bounds.Top).ThenBy(static line => line.Bounds.Left).Select(static line => line.Text));
        var merged = new List<SourceVisualStyleSpan>();
        foreach (var span in spans)
        {
            if (merged.Count > 0 && SameSpanStyle(merged[^1], span)
                && merged[^1].Style.Confidence != VisualStyleConfidence.Low && span.Style.Confidence != VisualStyleConfidence.Low
                && string.IsNullOrWhiteSpace(sourceText[(merged[^1].Start + merged[^1].Length)..span.Start]))
            {
                var previous = merged[^1];
                var left = Math.Min(previous.Bounds.Left, span.Bounds.Left); var top = Math.Min(previous.Bounds.Top, span.Bounds.Top);
                var right = Math.Max(previous.Bounds.Right, span.Bounds.Right); var bottom = Math.Max(previous.Bounds.Bottom, span.Bounds.Bottom);
                merged[^1] = previous with { Length = span.Start + span.Length - previous.Start,
                    Text = sourceText[previous.Start..(span.Start + span.Length)], Bounds = new(left, top, right-left, bottom-top) };
            }
            else merged.Add(span);
        }
        return merged;
    }

    private static bool SameSpanStyle(SourceVisualStyleSpan first, SourceVisualStyleSpan second)
    {
        var a = first.Style; var b = second.Style;
        var sizeA = a.EstimatedFontSizePixels ?? a.GlyphHeightPixels; var sizeB = b.EstimatedFontSizePixels ?? b.GlyphHeightPixels;
        return ColorDistance(a.ForegroundColor, b.ForegroundColor) < 36
            && Math.Max(sizeA, sizeB) <= Math.Min(sizeA, sizeB) * 1.20
            && a.FontCategory == b.FontCategory && a.FontWeight == b.FontWeight && a.IsItalic == b.IsItalic;
    }

    private static bool IsAdjacentDisplayName(OcrTextBlock name, IReadOnlyList<OcrTextBlock> blocks)
    {
        var text = name.Text.Trim();
        if (text.Length is < 1 or > 64 || text.Contains('@')
            || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 6
            || text[^1] is '.' or '?' or '!' or '。' or '？' or '！') return false;
        return blocks.Any(account => !ReferenceEquals(account, name)
            && Regex.IsMatch(account.Text.TrimStart(), @"^@[\p{L}\p{N}_]+(?:\s|[·•。．.]|$)")
            && account.Bounds.Left >= name.Bounds.Right - name.Bounds.Height * 0.2
            && account.Bounds.Left - name.Bounds.Right <= Math.Max(name.Bounds.Height, account.Bounds.Height) * 2.5
            && Math.Abs((name.Bounds.Top + name.Bounds.Height / 2)
                - (account.Bounds.Top + account.Bounds.Height / 2)) <= Math.Max(name.Bounds.Height, account.Bounds.Height) * 0.35);
    }

    private static IEnumerable<OcrTextBlock> RemoveLeadingDecorativeGlyph(OcrTextBlock block)
    {
        if (block.Words.Count < 2)
        {
            return [block];
        }
        var words = block.Words.OrderBy(static word => word.Bounds.Left).ToArray();
        var first = words[0];
        var next = words[1];
        var token = first.Text.Trim();
        var nextText = next.Text.Trim();
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(nextText)) return [block];

        var compact = first.Bounds.Width <= first.Bounds.Height * 2.2;
        var gap = next.Bounds.Left - first.Bounds.Right;
        var nearNext = gap >= -first.Bounds.Height * 0.2
            && gap <= Math.Max(first.Bounds.Height, next.Bounds.Height) * 1.6;
        var nextLooksLikeText = nextText.Count(char.IsLetterOrDigit) >= 3
            || nextText.Count(IsCjk) >= 2;
        var symbolLike = token.Length <= 3
            && token.All(static value => !char.IsLetterOrDigit(value) && value is not '_' and not '#' and not '@');
        // A punctuation-bearing word (¡An, D+, C++) or a single letter is still text.
        // Only independent scene/pixel evidence can classify letter-like OCR as decoration.
        if (!compact || !nearNext || !nextLooksLikeText || !symbolLike)
        {
            return [block];
        }

        return [CreateBlockFromWords(words[1..])];
    }

    private static OcrTextBlock TrimLeadingSeparatedDecoration(Bitmap source, OcrTextBlock block)
    {
        // Some recognizers return one word whose rectangle includes a separate
        // pictogram. The word may be "Search" or even "Q Search" while the
        // first ink island is the icon. Retain only the text island for masking
        // and placement; the original OCR word remains available as evidence.
        if (block.Words.Count != 1 || block.Bounds.IsEmpty) return block;
        var text = block.Text.Trim();
        var iconPrefix = Regex.Match(text, @"^(?<icon>\S)\s+(?<label>\S.{2,})$");
        if (text.Any(char.IsWhiteSpace)
            && (!iconPrefix.Success || !IsPictogramOcrGlyph(iconPrefix.Groups["icon"].Value[0])))
            return block;
        var label = iconPrefix.Success ? iconPrefix.Groups["label"].Value.Trim() : text;
        if (label.Count(char.IsLetterOrDigit) < 3) return block;

        var left = Math.Clamp((int)Math.Floor(block.Bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(block.Bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(block.Bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(block.Bounds.Bottom), top, source.Height);
        if (right - left < block.Bounds.Height * 2 || bottom <= top) return block;
        var backing = SampleBacking(source, block.Bounds);
        var inkColumns = new bool[right - left];
        for (var x = left; x < right; x++)
        for (var y = top; y < bottom; y++)
        {
            if (ColorDistance(source.GetPixel(x, y), backing) >= 30)
            {
                inkColumns[x - left] = true;
                break;
            }
        }

        var first = Array.FindIndex(inkColumns, static occupied => occupied);
        if (first < 0 || first > inkColumns.Length * 0.35) return block;
        var firstEnd = first;
        while (firstEnd + 1 < inkColumns.Length && inkColumns[firstEnd + 1]) firstEnd++;
        var next = firstEnd + 1;
        while (next < inkColumns.Length && !inkColumns[next]) next++;
        if (next == inkColumns.Length) return block;
        var iconWidth = firstEnd - first + 1;
        var gap = next - firstEnd - 1;
        var last = Array.FindLastIndex(inkColumns, static occupied => occupied);
        var height = block.Bounds.Height;
        if (iconWidth < height * 0.35 || iconWidth > height * 0.95
            || gap < Math.Max(7, height * 0.2)
            || gap < iconWidth * 0.4
            || last - next + 1 < height * 1.35)
            return block;

        var textLeft = Math.Max(block.Bounds.Left, left + next - 2);
        var bounds = new PixelRect(textLeft, block.Bounds.Top,
            Math.Max(1, block.Bounds.Right - textLeft), block.Bounds.Height);
        return new OcrTextBlock(label, bounds, [block.Words[0] with { Text = label, Bounds = bounds }]);
    }

    private static bool IsPictogramOcrGlyph(char value) =>
        value is 'Q' or 'O' or '0' or '口' || !char.IsLetterOrDigit(value);

    private static IEnumerable<OcrTextBlock> SplitDistantControlLabels(OcrTextBlock block)
    {
        var words = block.Words
            .Where(static word => !string.IsNullOrWhiteSpace(word.Text) && !word.Bounds.IsEmpty)
            .OrderBy(static word => word.Bounds.Left)
            .ToArray();
        if (words.Count(static word => IsSubstantialLabel(word.Text)) < 2) return [block];
        var minimumGap = Math.Max(36d, words.Max(static word => word.Bounds.Height) * 1.4);
        var starts = new List<int> { 0 };
        var right = words[0].Bounds.Right;
        for (var index = 1; index < words.Length; index++)
        {
            if (words[index].Bounds.Left - right >= minimumGap) starts.Add(index);
            right = Math.Max(right, words[index].Bounds.Right);
        }
        if (starts.Count == 1) return [block];
        starts.Add(words.Length);

        // Word boxes establish geometry. Slice the recognized line itself so
        // single-character words and punctuation without their own boxes reach translation.
        var offsets = new int[words.Length];
        var cursor = 0;
        for (var index = 0; index < words.Length; index++)
        {
            var token = words[index].Text.Trim();
            var offset = block.Text.IndexOf(token, cursor, StringComparison.Ordinal);
            if (offset < 0) return [block];
            offsets[index] = offset;
            cursor = offset + token.Length;
        }
        var pieces = new List<OcrTextBlock>();
        for (var piece = 0; piece + 1 < starts.Count; piece++)
        {
            var first = starts[piece];
            var end = starts[piece + 1];
            var textStart = first == 0 ? 0 : offsets[first];
            var textEnd = end == words.Length ? block.Text.Length : offsets[end];
            if (end - first >= 2 && LooksLikeChipIcon(words[first], words[first + 1])
                && string.IsNullOrWhiteSpace(block.Text[textStart..offsets[first]])
                && string.IsNullOrWhiteSpace(block.Text[(offsets[first] + words[first].Text.Trim().Length)..offsets[first + 1]]))
            {
                first++;
                textStart = offsets[first];
            }
            var visibleWords = words[first..end];
            var left = visibleWords[0].Bounds.Left;
            var top = visibleWords.Min(static word => word.Bounds.Top);
            var bottom = visibleWords.Max(static word => word.Bounds.Bottom);
            pieces.Add(block with
            {
                Text = block.Text[textStart..textEnd].Trim(),
                Bounds = new(left, top, visibleWords.Max(static word => word.Bounds.Right) - left, bottom - top),
                Words = visibleWords,
            });
        }
        return pieces;
    }

    private static bool IsSubstantialLabel(string value) =>
        value.Trim().Count(char.IsLetterOrDigit) >= 2;

    private static bool LooksLikeChipIcon(OcrWord first, OcrWord label)
    {
        var token = first.Text.Trim();
        if (token.Length != 1 || char.IsDigit(token[0]) || IsCjk(token[0])
            || token is "a" or "A" or "I" || !IsSubstantialLabel(label.Text)) return false;
        var icon = first.Bounds;
        var text = label.Bounds;
        var gap = text.Left - icon.Right;
        // A recognized symbol may be a small, wide, vertically centered graphic
        // immediately in front of the independently bounded label.
        return icon.Height <= text.Height * .82 && icon.Width >= icon.Height * .95
            && icon.Width >= text.Width / label.Text.Trim().Length * 1.5
            && gap >= -icon.Height * .4 && gap <= text.Height * .25
            && Math.Abs(icon.Top + icon.Height / 2 - text.Top - text.Height / 2) <= text.Height * .2;
    }

    private static OcrTextBlock TrimTrailingColoredDecoration(
        Bitmap source,
        OcrTextBlock block,
        IReadOnlyList<OcrTextBlock> siblings)
    {
        if (block.Words.Count != 1
            || block.Text.Any(char.IsWhiteSpace)
            || block.Text.Trim().Length < 2)
        {
            return block;
        }

        var backing = SampleBacking(source, block.Bounds);
        var style = SourceVisualStyleEstimator.EstimatePhysicalLine(source, block, siblings, backing);

        var left = Math.Clamp((int)Math.Floor(block.Bounds.Left), 0, source.Width);
        var top = Math.Clamp((int)Math.Floor(block.Bounds.Top), 0, source.Height);
        var right = Math.Clamp((int)Math.Ceiling(block.Bounds.Right), left, source.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(block.Bounds.Bottom), top, source.Height);
        var pixels = BitmapPixelRegion.ReadArgb(source, Rectangle.FromLTRB(left, top, right, bottom));
        Color At(int x, int y) => Color.FromArgb(pixels[(y - top) * (right - left) + x - left]);
        var stable = new List<(int X, int Y)>();
        var alternateTrailingInk = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var pixel = At(x, y);
            if (ColorDistance(pixel, backing) < 30) continue;
            if (ColorDistance(pixel, style.ForegroundColor) <= 56) stable.Add((x, y));
        }
        if (stable.Count < 6) return block;

        var stableLeft = stable.Min(static pixel => pixel.X);
        var stableRight = stable.Max(static pixel => pixel.X) + 1;
        var minimumTrim = Math.Max(4, block.Bounds.Height * 0.18);
        var stableWidth = stableRight - stableLeft;
        if (stableLeft > block.Bounds.Left + block.Bounds.Height * 0.4
            || stableWidth < block.Bounds.Width * 0.35
            || block.Bounds.Right - stableRight < minimumTrim)
        {
            return block;
        }

        var stablePixels = stable.ToHashSet();
        var alternatePixels = new List<(int X, int Y)>();
        for (var y = top; y < bottom; y++)
        for (var x = stableRight; x < right; x++)
        {
            var pixel = At(x, y);
            if (ColorDistance(pixel, backing) >= 30
                && ColorDistance(pixel, style.ForegroundColor) >= MaterialColorDistance)
            {
                alternateTrailingInk++;
                alternatePixels.Add((x, y));
            }
        }
        if (alternateTrailingInk < 4) return block;
        // A thin terminal stem can contain only complementary ClearType
        // fringes. Require a two-dimensional patch of its own color before
        // excluding a trailing graphic from the text and erasure bounds.
        var supported = alternatePixels.Any(p =>
        {
            if (p.X + 1 >= right || p.Y + 1 >= bottom) return false;
            var color = At(p.X, p.Y);
            return ColorDistance(color, At(p.X + 1, p.Y)) < 24
                && ColorDistance(color, At(p.X, p.Y + 1)) < 24
                && ColorDistance(color, At(p.X + 1, p.Y + 1)) < 24;
        });
        if (!supported) return block;
        var touchingPixels = alternatePixels
            .Where(pixel => Enumerable.Range(-1, 3).Any(dx =>
                Enumerable.Range(-1, 3).Any(dy => stablePixels.Contains((pixel.X + dx, pixel.Y + dy)))))
            .ToArray();
        var touchingRows = touchingPixels.Select(static pixel => pixel.Y).Distinct().Count();
        var minimumBroadConnection = Math.Max(3, (int)Math.Ceiling(block.Bounds.Height * 0.12));
        var isBroadlyConnectedText = touchingPixels.Length >= minimumBroadConnection
            && touchingRows >= minimumBroadConnection;
        if (isBroadlyConnectedText) return block;

        var trimmedRight = Math.Min(block.Bounds.Right, stableRight + 2);
        var bounds = new PixelRect(
            block.Bounds.Left,
            block.Bounds.Top,
            Math.Max(1, trimmedRight - block.Bounds.Left),
            block.Bounds.Height);
        return new OcrTextBlock(block.Text, bounds, [new OcrWord(block.Text, bounds)]);
    }

    private static OcrTextBlock CreateBlockFromWords(IReadOnlyList<OcrWord> words)
    {
        var left = words.Min(static word => word.Bounds.Left);
        var top = words.Min(static word => word.Bounds.Top);
        var right = words.Max(static word => word.Bounds.Right);
        var bottom = words.Max(static word => word.Bounds.Bottom);
        var text = JoinWords(words);
        var bounds = new PixelRect(left, top, right - left, bottom - top);
        return new OcrTextBlock(text, bounds, [new OcrWord(text, bounds)]);
    }

    private static string JoinWords(IReadOnlyList<OcrWord> words)
    {
        var result = words[0].Text;
        for (var index = 1; index < words.Count; index++)
        {
            var previous = result.Length == 0 ? '\0' : result[^1];
            var next = words[index].Text.Length == 0 ? '\0' : words[index].Text[0];
            if (!IsCjk(previous) || !IsCjk(next)) result += " ";
            result += words[index].Text;
        }
        return result.Trim();
    }

    private static IEnumerable<OcrTextBlock> SplitTranslationLinkPrefix(OcrTextBlock block)
    {
        const string prefix = "Show translation";
        var words = block.Words.OrderBy(static word => word.Bounds.Left).ToArray();
        if (words.Length >= 3
            && string.Equals(words[0].Text, "Show", StringComparison.OrdinalIgnoreCase)
            && string.Equals(words[1].Text, "translation", StringComparison.OrdinalIgnoreCase))
        {
            yield return CreateBlockFromWords(words[..2]);
            yield return CreateBlockFromWords(words[2..]);
            yield break;
        }

        var text = block.Text.Trim();
        if (text.Length <= prefix.Length
            || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !char.IsWhiteSpace(text[prefix.Length]))
        {
            yield return block;
            yield break;
        }

        var suffix = text[prefix.Length..].TrimStart();
        if (suffix.Length == 0)
        {
            yield return block;
            yield break;
        }

        // PP-OCR may return a complete line as one word. Use a bounded character
        // proportion only for this exact link prefix; it keeps the link separate
        // without treating arbitrary body text as a UI control.
        var splitRatio = prefix.Length / (double)text.Length;
        var splitX = block.Bounds.Left + block.Bounds.Width * splitRatio;
        var prefixBounds = new PixelRect(
            block.Bounds.Left,
            block.Bounds.Top,
            Math.Max(1, splitX - block.Bounds.Left),
            block.Bounds.Height);
        var bodyBounds = new PixelRect(
            splitX,
            block.Bounds.Top,
            Math.Max(1, block.Bounds.Right - splitX),
            block.Bounds.Height);
        yield return new OcrTextBlock(prefix, prefixBounds, [new OcrWord(prefix, prefixBounds)]);
        yield return new OcrTextBlock(suffix, bodyBounds, [new OcrWord(suffix, bodyBounds)]);
    }

    private static IEnumerable<OcrTextBlock> SplitInlineIdentityBadge(OcrTextBlock block)
    {
        if (block.Words.Count < 2) return [block];
        var words = block.Words.OrderBy(static word => word.Bounds.Left).ToArray();
        var identity = words[0].Text.Trim();
        var remaining = words.Skip(1).ToArray();
        var isTechnicalIdentity = identity.Contains('@')
            || identity.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || identity.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("/", StringComparison.Ordinal)
            || identity.Contains("\\", StringComparison.Ordinal);
        if (!isTechnicalIdentity || remaining.Any(static word => word.Text.Trim().Length > 12)) return [block];

        return words.Select(static word => new OcrTextBlock(word.Text, word.Bounds, [word])).ToArray();
    }

    private static bool IsChineseProse(string text) =>
        !text.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\uff66' and <= '\uff9d'
            or >= '\uac00' and <= '\ud7af')
        && text.Count(c => c is >= '\u3400' and <= '\u9fff') > 0
        && text.Count(c => c is >= '\u3400' and <= '\u9fff') >= Regex.Matches(text,@"[A-Za-z]+(?:['-][A-Za-z]+)*").Count;

    private static string ScriptFamily(string text) =>
        text.Any(c=>c is >= '\u3040' and <= '\u30ff' or >= '\uff66' and <= '\uff9d') ? "ja"
        : text.Any(c=>c is >= '\uac00' and <= '\ud7af') ? "ko"
        : text.Any(c=>c is >= '\u0400' and <= '\u052f') ? "cyrillic"
        : text.Any(c=>c is >= '\u0600' and <= '\u06ff') ? "arabic"
        : IsChineseProse(text) ? "zh" : "latin";

    private static VisualTextRegion CreateRegion(
        int index,
        IReadOnlyList<OcrTextBlock> lines,
        double medianHeight,
        VisualTextRole? knownRole)
    {
        var ordered = lines.OrderBy(static line => line.Bounds.Top).ThenBy(static line => line.Bounds.Left).ToArray();
        var left = ordered.Min(static line => line.Bounds.Left);
        var top = ordered.Min(static line => line.Bounds.Top);
        var right = ordered.Max(static line => line.Bounds.Right);
        var bottom = ordered.Max(static line => line.Bounds.Bottom);
        var bounds = new PixelRect(left, top, right - left, bottom - top);
        var role = knownRole ?? Classify(ordered, medianHeight);
        var confidence = ordered.Length >= 2
            ? VisualStructureConfidence.High
            : role == VisualTextRole.Uncertain
                ? VisualStructureConfidence.Low
                : VisualStructureConfidence.Medium;
        return new VisualTextRegion(
            $"r{index}",
            string.Join('\n', ordered.Select(static line => line.Text)),
            ordered,
            bounds,
            role,
            confidence);
    }

    private static VisualTextRole Classify(
        IReadOnlyList<OcrTextBlock> lines,
        double medianHeight)
    {
        if (lines.All(line => IsMetadata(line, medianHeight))) return VisualTextRole.Metadata;
        if (lines.Count >= 2) return VisualTextRole.Body;
        var line = lines[0];
        if (IsMetadata(line, medianHeight)) return VisualTextRole.Metadata;
        if (line.Text.Trim().Length >= 12 && line.Text.Trim()[^1] is '.' or '?' or '!' or '。' or '？' or '！')
            return VisualTextRole.Body;
        // Semantic names do not establish physical controls. Only proven scene
        // cells provide their bounds; unknown single lines remain text.

        if (line.Bounds.Height >= medianHeight * 1.15) return VisualTextRole.Heading;
        return VisualTextRole.Body;
    }

    private static bool IsMetadata(OcrTextBlock block, double medianHeight)
    {
        if (block.Bounds.Height <= medianHeight * 0.7) return true;
        var text = block.Text.Trim();
        return IsSocialIdentityRow(text)
            || Regex.IsMatch(text, @"^(?:[OQIil|uUtThHC]+\s*)?\d+(?:[.,]\d+)?[KkMmBb]?$")
            || Regex.IsMatch(text, @"^@[\p{L}\p{N}_]+$")
            || Regex.IsMatch(text, @"^\d+\s+(?:hours?|minutes?)\s+ago$", RegexOptions.IgnoreCase)
            || (text.Contains("posts", StringComparison.OrdinalIgnoreCase) && text.Any(char.IsDigit))
            || text.Contains("trending", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Joined ", StringComparison.OrdinalIgnoreCase)
            || text.Contains(" Following", StringComparison.OrdinalIgnoreCase)
            || text.Contains(" Followers", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Not followed", StringComparison.OrdinalIgnoreCase)
            || (text.Contains('@') && (text.Contains("·") || text.EndsWith('h')
                || Regex.IsMatch(text, @"@[\p{L}\p{N}_]+\s+(?:(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\s+\d{1,2}|" + SocialTimestamp.Amount + ")$", RegexOptions.IgnoreCase)));
    }

    private static bool IsSocialIdentityRow(string text)
    {
        if(text.Length>96) return false;
        var account=Regex.Match(text,@"(?<![\p{L}\p{N}_])@[A-Za-z0-9_]+");
        if(!account.Success || account.Index>48) return false;
        var tail=Regex.Replace(text[(account.Index+account.Length)..],@"[\s·•。．.]",string.Empty);
        return Regex.IsMatch(tail,@"^(?:(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\d{1,2}|" + SocialTimestamp.Amount + ")$",RegexOptions.IgnoreCase);
    }

    private static Color SampleBacking(Bitmap source, PixelRect bounds)
    {
        var innerLeft = Math.Clamp((int)Math.Floor(bounds.Left), 0, source.Width);
        var innerTop = Math.Clamp((int)Math.Floor(bounds.Top), 0, source.Height);
        var innerRight = Math.Clamp((int)Math.Ceiling(bounds.Right), innerLeft, source.Width);
        var innerBottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), innerTop, source.Height);
        var left = Math.Clamp(innerLeft - 2, 0, source.Width - 1);
        var top = Math.Clamp(innerTop - 2, 0, source.Height - 1);
        var right = Math.Clamp(innerRight + 2, left + 1, source.Width);
        var bottom = Math.Clamp(innerBottom + 2, top + 1, source.Height);
        var width = right - left;
        var pixels = BitmapPixelRegion.ReadArgb(source, new Rectangle(left, top, width, bottom - top));
        Span<int> bins = stackalloc int[3 * 256];
        bins.Clear();
        var count = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            if (x >= innerLeft && x < innerRight && y >= innerTop && y < innerBottom) continue;
            var color = pixels[(y - top) * width + x - left];
            bins[(color >> 16) & 255]++;
            bins[256 + ((color >> 8) & 255)]++;
            bins[512 + (color & 255)]++;
            count++;
        }
        if (count == 0) return Color.FromArgb(pixels[0]);
        return Color.FromArgb(255, MedianChannel(bins[..256], count),
            MedianChannel(bins[256..512], count), MedianChannel(bins[512..], count));
    }

    private static int MedianChannel(ReadOnlySpan<int> bins, int count)
    {
        var rank = (count - 1) / 2;
        var index = 0;
        while (rank >= bins[index]) rank -= bins[index++];
        if (count % 2 != 0 || rank + 1 < bins[index]) return index;
        var next = index + 1;
        while (bins[next] == 0) next++;
        return (int)Math.Round((index + next) / 2d);
    }

    private static bool IsHashtag(string text) => text.TrimStart().StartsWith('#');

    private static bool IsTranslationLink(string text)
    {
        const string label = "Show translation";
        var value = text.Trim();
        return value.StartsWith(label, StringComparison.OrdinalIgnoreCase)
            && value[label.Length..].All(static character => !char.IsLetterOrDigit(character));
    }

    private static bool IsHangul(char value) => value is >= '\uac00' and <= '\ud7af';

    private static bool IsCjk(char value) => value is >= '\u3040' and <= '\u30ff'
        or >= '\u3400' and <= '\u9fff'
        or >= '\uf900' and <= '\ufaff';

    private static double ColorDistance(Color first, Color second)
    {
        var red = first.R - second.R;
        var green = first.G - second.G;
        var blue = first.B - second.B;
        return Math.Sqrt(red * red + green * green + blue * blue);
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0) return 0;
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2
            : ordered[middle];
    }
}
