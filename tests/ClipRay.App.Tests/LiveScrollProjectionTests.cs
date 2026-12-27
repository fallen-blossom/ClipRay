using System.Drawing;
using System.Drawing.Imaging;
using ClipRay.App.LiveTranslation;
using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.Core.Geometry;

internal static class LiveScrollProjectionTests
{
    public static void Run()
    {
        foreach (var delta in new[] { -32, 32 })
        {
            using var before = Source(0, false);
            using var after = Source(delta, false);
            var original = Items();
            var snapshot = new LiveTranslationPixelSnapshot(before);
            var witness = LiveTranslationRegionWitness.Create(snapshot, original);
            var cache = new LiveTranslationLayoutCache();
            cache.Commit(original);
            var identities = original.Select(cache.ObjectId).ToArray();
            var projected = witness.FollowVerticalMotion(new(after));
            Require(projected.HasMovement && projected.Objects.Count == 4, "Ordinary scroll lost a visible object.");
            cache.CommitMapped(projected.Objects);
            for (var index = 0; index < original.Length; index++)
            {
                var pair = projected.Objects.Single(pair => ReferenceEquals(pair.Previous, original[index]));
                var expected = index == 0 ? 0 : delta;
                Require(pair.Current.Bounds.Y == pair.Previous.Bounds.Y + expected
                    && pair.Current.PatchBounds.Y == pair.Previous.PatchBounds.Y + expected
                    && pair.Current.TextLayout == pair.Previous.TextLayout
                    && pair.Current.SourceRegion!.Id == pair.Previous.SourceRegion!.Id
                    && pair.Current.Text == pair.Previous.Text && cache.ObjectId(pair.Current) == identities[index],
                    "Scroll changed typography, identity, source coordinates or fixed heading.");
            }
            Require(!projected.Witness.FollowVerticalMotion(new(after)).HasMovement, "A static frame moved twice.");
            var restored = projected.Witness.FollowVerticalMotion(snapshot);
            Require(restored.HasMovement && restored.Objects.All(pair => original.Any(item =>
                item.SourceRegion!.Id == pair.Current.SourceRegion!.Id && item.Bounds == pair.Current.Bounds)),
                "Reverse scroll did not restore the original coordinates.");
        }
        using (var before = Source(0, false))
        using (var edited = Source(-32, true))
        {
            var items = Items();
            var witness = LiveTranslationRegionWitness.Create(new(before), items);
            var projection = witness.FollowVerticalMotion(new(edited));
            Require(projection.HasMovement && projection.Objects.Count == 3
                && !projection.Objects.Any(pair => pair.Previous.SourceRegion!.Id == "row-1"),
                "A changed row acquired an old translated patch during scroll.");
        }
        using (var blank = new Bitmap(400, 330))
        {
            using (var graphics = Graphics.FromImage(blank)) graphics.Clear(Color.White);
            var witness = LiveTranslationRegionWitness.Create(new(blank), [Items()[1]]);
            Require(!witness.FollowVerticalMotion(new(blank)).HasMovement, "Flat backing invented movement.");
        }
        Console.WriteLine("LIVE_SCROLL_PROJECTION_TESTS_PASSED");
    }

    private static InPlaceLayoutItem[] Items() => Enumerable.Range(-1, 4).Select(index =>
    {
        var bounds = new PixelRect(60, index < 0 ? 12 : 100 + index * 60, 170, 24);
        var block = new OcrTextBlock(index < 0 ? "Title" : "File " + index, bounds, []);
        return new InPlaceLayoutItem(block, "译文" + index, bounds, InPlaceBackgroundMode.FlatSampled,
            Color.White, Color.Black, TextLayout: new(true, 18, 22, SourceFontWeight.Normal,
                SourceFontCategory.SansSerif, false, SourceTextAlignment.Left, 0, "Segoe UI")
                { BaselineOffsetPixels = 18 },
            SourceRegion: new(index < 0 ? "heading" : "row-" + index, block.Text, [block], bounds,
                index < 0 ? VisualTextRole.Heading : VisualTextRole.Control, VisualStructureConfidence.High))
            { ErasureBounds = new(bounds.X, bounds.Y, 125, 24) };
    }).ToArray();

    private static Bitmap Source(int delta, bool changed)
    {
        var bitmap = new Bitmap(400, 330, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.FillRectangle(Brushes.Navy, 65, 16, 75, 14);
        for (var index = 0; index < 3; index++)
        {
            var top = 100 + index * 60 + delta;
            graphics.FillRectangle(Brushes.Black, 66, top + 3, 20 + index * 15, 15);
            graphics.FillRectangle(Brushes.DarkRed, 120 + index * 7, top + 7, 13, 8);
            if (changed && index == 1) graphics.FillRectangle(Brushes.Blue, 145, top + 1, 9, 18);
        }
        return bitmap;
    }
    private static void Require(bool condition, string reason)
    { if (!condition) throw new InvalidOperationException(reason); }
}
