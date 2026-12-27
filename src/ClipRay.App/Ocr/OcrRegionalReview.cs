using System.Drawing;
using ClipRay.Core.Geometry;

namespace ClipRay.App.Ocr;

/// <summary>Review uncertain complete lines without rerunning good siblings through every engine.</summary>
internal static class OcrRegionalReview
{
    // The v6 detector otherwise scales even a thumbnail to a 736px side.
    internal const int CompactSide = 192;
    private sealed record Region(Rectangle Bounds, IReadOnlyList<int> Lines);

    internal sealed class FallbackWork
    {
        internal int Calls { get; private set; }
        internal long CropPixels { get; private set; }

        internal void RecordCall(Bitmap crop)
        {
            Calls++;
            CropPixels += (long)crop.Width * crop.Height;
        }
    }

    internal static async Task<IReadOnlyList<OcrWord>> ReviewAsync(Bitmap bitmap,
        IReadOnlyList<OcrWord> primary, IOcrRuntime fallback, CancellationToken token,
        FallbackWork? work = null, IOcrRuntime? compactReview = null)
    {
        var replacements = new Dictionary<int, IReadOnlyList<OcrWord>>();
        var bounds = primary.Select(line => line.Bounds).ToArray();
        var markers = RepeatedRowMarkers.Find(bitmap, primary.Select(line => (line.Text, line.Bounds)).ToArray());
        var uncertain = Enumerable.Range(0, primary.Count)
            .Where(index => !markers.Contains(bounds[index])
                && OcrQualityPolicy.NeedsReview([primary[index]], bitmap.Width, bitmap.Height));
        // A narrow pair of digits can collapse into one glyph despite reasonable
        // confidence. Use only one compact read here, never an extra full fallback.
        if (compactReview is not null)
        {
            foreach (var index in SuspectedShortNumbers(primary))
            {
                token.ThrowIfCancellationRequested();
                var region = Regions(bounds, [index], bitmap.Width, bitmap.Height).SingleOrDefault();
                if (region is null || region.Bounds.Width * 1.5 > CompactSide || region.Bounds.Height > CompactSide) continue;
                var read = await ReadRegionAsync(bitmap, region.Bounds, compactReview, token, work, widen: true).ConfigureAwait(false);
                if (read is [{ Evidence.RawScore: >= .90 } number]
                    && number.Text.Trim() == NumberBetweenPeers(primary, primary[index])
                    && Owner(number.Bounds, bounds) == index
                    && Accepted(primary[index], read) is { } accepted)
                    replacements[index] = accepted;
            }
        }
        foreach (var region in Regions(bounds, uncertain, bitmap.Width, bitmap.Height))
        {
            // A single short line can be confirmed at a smaller detector size.
            // An isolated glyph still needs normal review. A numeric sequence
            // can corroborate a separate high-confidence read, never supply text.
            if (compactReview is not null && region.Lines is [var target]
                && region.Bounds.Width <= CompactSide && region.Bounds.Height <= CompactSide
                && primary[target] is { IsDetectedLine: true } lineToCheck)
            {
                var horizontal = lineToCheck.Bounds.Width >= lineToCheck.Bounds.Height * 1.3
                    && lineToCheck.Text.Trim().EnumerateRunes().Take(2).Count() == 2;
                var sequence = horizontal ? null : NumberBetweenPeers(primary, lineToCheck);
                if (horizontal || sequence != null && lineToCheck.Text.Trim() != sequence)
                {
                    var attempt = await ReadRegionAsync(bitmap, region.Bounds, compactReview, token, work).ConfigureAwait(false);
                    if (attempt is [{ Evidence.RawScore: >= .90 } candidate]
                        && (horizontal ? candidate.Text.Count(char.IsLetterOrDigit) >= 2 : candidate.Text.Trim() == sequence)
                        && Owner(candidate.Bounds, bounds) == target
                        && Accepted(lineToCheck, attempt) is { } accepted)
                    {
                        replacements[target] = accepted;
                        continue;
                    }
                }
            }
            var restored = await ReadRegionAsync(bitmap, region.Bounds, fallback, token, work).ConfigureAwait(false);
            foreach (var index in region.Lines)
            {
                var line = primary[index];
                // A crop also contains context from adjacent rows/cells. Assign observations
                // to their strongest original owner instead of adding them as duplicate text.
                var compatible = restored.Where(word => Owner(word.Bounds, bounds) == index).ToArray();
                if (Accepted(line, compatible) is { } chosen) replacements[index] = chosen;
            }
        }
        // Replacements are separate from source evidence; no primary object is mutated.
        return primary.SelectMany((line, index) => replacements.TryGetValue(index, out var replacement)
            ? replacement : [line]).OrderBy(word => word.Bounds.Top).ThenBy(word => word.Bounds.Left).ToArray();
    }

    internal static IEnumerable<int> SuspectedShortNumbers(IReadOnlyList<OcrWord> words)
    {
        if (words.Count < 3) yield break;
        for (int index = 0; index < words.Count; index++)
        {
            var line = words[index];
            if (line is { IsDetectedLine: true, IsColumnIcon: false, Evidence.RawScore: >= .65 and < .90 }
                && line.Text.Trim() is [>= '0' and <= '9'] && line.Bounds.Height > 12
                && NumberBetweenPeers(words, line) is { Length: > 1 })
                yield return index;
        }
    }

    private static string? NumberBetweenPeers(IReadOnlyList<OcrWord> words, OcrWord line)
    {
        var box = line.Bounds;
        if (line.Text.Trim().Length != 1 || box.Height < 12 || box.Width / box.Height is < .65 or > 1.5)
            return null;

        OcrWord? above = null, below = null;
        var up = double.PositiveInfinity;
        var down = double.PositiveInfinity;
        foreach (var other in words)
        {
            var otherBox = other.Bounds;
            if (ReferenceEquals(line, other) || Math.Abs(otherBox.X + otherBox.Width / 2 - box.X - box.Width / 2) > box.Height * .4)
                continue;
            var dy = otherBox.Y + otherBox.Height / 2 - box.Y - box.Height / 2;
            if (Math.Abs(dy) < box.Height) return null;
            if (dy < 0 && -dy < up) { above = other; up = -dy; }
            if (dy > 0 && dy < down) { below = other; down = dy; }
        }

        static int SingleIndex(OcrWord? word)
        {
            if (word is not { IsDetectedLine: true, Evidence.RawScore: >= .8 }) return -1;
            var text = word.Text.Trim();
            if (text.Length is 0 or > 3 || text.Length > 1 && text[0] == '0' || !text.All(char.IsAsciiDigit)) return -1;
            return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (up > box.Height * 6 || down > box.Height * 6 || Math.Abs(up - down) > Math.Min(up, down) * .15)
            return null;
        var first = SingleIndex(above);
        var last = SingleIndex(below);
        return first >= 0 && last == first + 2
            ? (first + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static IReadOnlyList<OcrWord>? Accepted(OcrWord line, IReadOnlyList<OcrWord> compatible)
    {
        if (!CoversCompleteLine(line.Bounds, compatible)) return null;
        var chosen = OcrQualityPolicy.Choose([line], compatible);
        return chosen.Count == 1 && ReferenceEquals(chosen[0], line) ? null : chosen;
    }

    internal static async Task<IReadOnlyList<OcrWord>> RecoverMissingAsync(Bitmap bitmap, IReadOnlyList<OcrWord> primary,
        IReadOnlyList<PixelRect> missing, IOcrRuntime fallback, CancellationToken token, FallbackWork? work = null)
    {
        var bounds = primary.Select(line => line.Bounds).Concat(missing).ToArray();
        var recovered = new List<OcrWord>();
        foreach (var region in Regions(bounds, Enumerable.Range(primary.Count, missing.Count), bitmap.Width, bitmap.Height))
        {
            var words = await ReadRegionAsync(bitmap, region.Bounds, fallback, token, work).ConfigureAwait(false);
            // The fallback will also read nearby text. Assign each observation
            // once and keep recognized primary lines as the strongest owners.
            var owners = words.Select(word => (Word: word, Index: Owner(word.Bounds, bounds))).ToArray();
            foreach (var index in region.Lines)
            {
                var anchor = bounds[index];
                var compatible = owners.Where(item => item.Index == index && !item.Word.Bounds.IsEmpty
                    && CenterIsInside(item.Word.Bounds, anchor)
                    && !bounds.Take(primary.Count).Any(known => Intersection(known, item.Word.Bounds)
                        >= item.Word.Bounds.Width * item.Word.Bounds.Height * .35))
                    .Select(item => item.Word).ToArray();
                var blocks = OcrBlockGrouping.GroupWords(compatible);
                if (blocks.Count != 1) continue;
                var line = blocks[0];
                // A narrow fragment or decoration does not recover an entire unread line.
                var width = Math.Min(line.Bounds.Right, anchor.Right) - Math.Max(line.Bounds.Left, anchor.Left);
                if (width < anchor.Width * .65 || !line.Text.Any(char.IsLetterOrDigit)) continue;
                recovered.Add(new OcrWord(line.Text, anchor, compatible[0].Evidence)
                {
                    IsDetectedLine = true,
                    RecognitionWords = line.Words,
                });
            }
        }
        return recovered.Count == 0 ? primary
            : primary.Concat(recovered).OrderBy(word => word.Bounds.Top).ThenBy(word => word.Bounds.Left).ToArray();
    }

    private static async Task<IReadOnlyList<OcrWord>> ReadRegionAsync(Bitmap bitmap, Rectangle bounds,
        IOcrRuntime fallback, CancellationToken token, FallbackWork? work, bool widen = false)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var crop = widen ? WidenNumber(bitmap, bounds) : bitmap.Clone(bounds, bitmap.PixelFormat);
            work?.RecordCall(crop);
            var alternatives = await fallback.RecognizeAsync(crop, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var scaleX = bounds.Width / (double)crop.Width;
            return alternatives.Select(word => Offset(word, bounds.X, bounds.Y, scaleX)).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch { token.ThrowIfCancellationRequested(); return []; }
    }

    private static Bitmap WidenNumber(Bitmap source, Rectangle bounds)
    {
        var result = new Bitmap((int)(bounds.Width * 1.5), bounds.Height);
        try
        {
            using var g = Graphics.FromImage(result);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(source, new Rectangle(Point.Empty, result.Size), bounds, GraphicsUnit.Pixel);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private static IEnumerable<Region> Regions(IReadOnlyList<PixelRect> words, IEnumerable<int> indices, int width, int height)
    {
        var regions = new List<Region>();
        foreach (var index in indices)
        {
            var line = words[index];
            if (line.IsEmpty) continue;
            var padding = Math.Max(12, (int)Math.Ceiling(line.Height));
            var left = (int)Math.Clamp(Math.Floor(line.Left) - padding, 0, width);
            var top = (int)Math.Clamp(Math.Floor(line.Top) - padding, 0, height);
            var right = (int)Math.Clamp(Math.Ceiling(line.Right) + padding, left, width);
            var bottom = (int)Math.Clamp(Math.Ceiling(line.Bottom) + padding, top, height);
            if (right <= left || bottom <= top) continue;
            var bounds = Rectangle.FromLTRB(left, top, right, bottom);
            var members = new List<int> { index };
            for (var other = 0; other < regions.Count;)
            {
                if (!regions[other].Bounds.IntersectsWith(bounds)) { other++; continue; }
                bounds = Rectangle.Union(bounds, regions[other].Bounds);
                members.AddRange(regions[other].Lines);
                regions.RemoveAt(other);
                other = 0;
            }
            regions.Add(new(bounds, members));
        }
        return regions;
    }

    private static int Owner(PixelRect observation, IReadOnlyList<PixelRect> primary)
    {
        var best = -1;
        var intersection = 0d;
        for (var index = 0; index < primary.Count; index++)
        {
            var area = Intersection(observation, primary[index]);
            if (area <= intersection) continue;
            intersection = area;
            best = index;
        }
        return best;
    }

    private static bool CoversCompleteLine(PixelRect source, IReadOnlyList<OcrWord> words)
    {
        if (words.Count == 0) return false;
        var left = words.Min(word => word.Bounds.Left); var top = words.Min(word => word.Bounds.Top);
        var right = words.Max(word => word.Bounds.Right); var bottom = words.Max(word => word.Bounds.Bottom);
        // Reuse the existing .75 complete-line envelope threshold, measuring against the
        // source line rather than the smaller box. A tiny high-confidence glyph inside
        // a long low-confidence line cannot establish coverage of that complete line.
        return Intersection(source, new(left, top, right - left, bottom - top))
            / Math.Max(1, source.Width * source.Height) >= .75;
    }

    private static double Intersection(PixelRect first, PixelRect second)
        => Math.Max(0, Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left))
            * Math.Max(0, Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top));

    private static bool CenterIsInside(PixelRect bounds, PixelRect owner)
    {
        var x = bounds.X + bounds.Width / 2;
        var y = bounds.Y + bounds.Height / 2;
        return x >= owner.Left && x <= owner.Right && y >= owner.Top && y <= owner.Bottom;
    }

    private static OcrWord Offset(OcrWord word, double x, double y, double scaleX) => word with
    {
        Bounds = new(word.Bounds.X * scaleX + x, word.Bounds.Y + y, word.Bounds.Width * scaleX, word.Bounds.Height),
        RecognitionWords = word.RecognitionWords.Select(child => Offset(child, x, y, scaleX)).ToArray(),
        NativeWhitespaceRepair = word.NativeWhitespaceRepair is { } repair ? repair with {
            Words = Array.AsReadOnly(repair.Words.Select(child => Offset(child, x, y, scaleX)).ToArray()) } : null,
    };
}
