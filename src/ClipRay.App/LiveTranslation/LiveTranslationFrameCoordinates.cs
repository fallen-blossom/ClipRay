using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

namespace ClipRay.App.LiveTranslation;

public static class LiveTranslationFrameCoordinates
{
    public static LiveTranslationFrame Offset(LiveTranslationFrame frame,int x,int y)
        => Transform(frame, x, y, preserveRegionIds: false);

    // Motion changes coordinates, not the identity of the observed text object.
    internal static LiveTranslationFrame Translate(LiveTranslationFrame frame, int x, int y)
        => Transform(frame, x, y, preserveRegionIds: true);

    private static LiveTranslationFrame Transform(LiveTranslationFrame frame, int x, int y, bool preserveRegionIds)
    {
        PixelRect Bounds(PixelRect bounds)=>new(bounds.X+x,bounds.Y+y,bounds.Width,bounds.Height);
        OcrWord Word(OcrWord word)=>word with {Bounds=Bounds(word.Bounds),
            RecognitionWords=word.RecognitionWords.Select(Word).ToArray(),
            NativeWhitespaceRepair=word.NativeWhitespaceRepair is { } repair ? repair with {
                Words=Array.AsReadOnly(repair.Words.Select(Word).ToArray()) } : null};
        OcrTextBlock Block(OcrTextBlock block)=>block with { Bounds=Bounds(block.Bounds),
            SelectionBounds=block.SelectionBounds is { } clip ? Bounds(clip) : null,
            Words=block.Words.Select(Word).ToArray(),
            PrimaryRecognitionWords=block.PrimaryRecognitionWords.Select(Word).ToArray() };
        VisualTextRegion Region(VisualTextRegion region)
        {
            var absolute = Bounds(region.Bounds);
            return region with {
                Id=preserveRegionIds ? region.Id
                    : FormattableString.Invariant($"{region.Id}:crop:{absolute.X:R}:{absolute.Y:R}:{absolute.Width:R}:{absolute.Height:R}"),
                Bounds=absolute, Lines=region.Lines.Select(Block).ToArray(),
                SourceStyleSpans=region.SourceStyleSpans.Select(span=>span with {Bounds=Bounds(span.Bounds)}).ToArray(),
                 SceneContainer=region.SceneContainer is {} container ? container with {
                     Bounds=Bounds(container.Bounds),TextBounds=Bounds(container.TextBounds),
                     ProtectedBounds=container.ProtectedBounds.Select(Bounds).ToArray() } : null,
                 SourceSlots=region.SourceSlots.Select(slot=>slot with {
                     SourceBlock=Block(slot.SourceBlock),TextBounds=Bounds(slot.TextBounds) }).ToArray(),
                OriginalOcrWords=region.OriginalOcrWords.Select(Word).ToArray() };
        }
        return frame with {
            LayoutItems=frame.LayoutItems.Select(item=>item with { Bounds=Bounds(item.Bounds),
                TextLayout=item.TextLayout?.RenderPlan is { } plan ? item.TextLayout with {
                    RenderPlan=plan with { SourceAnchor=Bounds(plan.SourceAnchor),
                        AvailableRegion=Bounds(plan.AvailableRegion) } } : item.TextLayout,
                ErasureBounds=item.ErasureBounds is {} erasure ? Bounds(erasure) : null,
                SourceBlock=Block(item.SourceBlock),SourceRegion=item.SourceRegion is null?null:Region(item.SourceRegion) }).ToArray(),
            SourceRegions=frame.SourceRegions.Select(Region).ToArray(),
            ReadingItems=frame.ReadingItems.Select(item=>item with {Region=Region(item.Region)}).ToArray(),
            ReadingCandidates=frame.ReadingCandidates.Select(item=>item with {Region=Region(item.Region)}).ToArray(),
            ExpectedLayoutRegions=frame.ExpectedLayoutRegions?.Select(Region).ToArray()
        };
    }
}
