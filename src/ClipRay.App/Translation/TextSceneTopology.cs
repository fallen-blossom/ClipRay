using System.Drawing;
using ClipRay.App.Ocr;
using ClipRay.Core.Geometry;
using ClipRay.App.Translation.Upstream.Umi;

namespace ClipRay.App.Translation;

public enum TextSceneContainerKind { RepeatedRow, HorizontalRow }

/// <summary>A physical text cell. Its available space is independent of its source ink.</summary>
public sealed record TextSceneContainer(string Id, TextSceneContainerKind Kind, PixelRect Bounds,
    PixelRect TextBounds, int RowIndex, int ColumnIndex, IReadOnlyList<PixelRect> ProtectedBounds);

/// <summary>Original recognition evidence survives normalization, including rejected decoration.</summary>
public sealed record TextSceneSourceSlot(string Id, OcrTextBlock SourceBlock, PixelRect TextBounds,
    bool IsDecoration);

internal sealed record TextSceneCell(OcrTextBlock TextBlock, TextSceneContainer Container,
    IReadOnlyList<TextSceneSourceSlot> SourceSlots);

/// <summary>
/// Adapts Umi-OCR's whitespace layout nodes and overlapping row bands to display containers.
/// The upstream nodes provide geometry, not semantic UI identity or paragraph merging.
/// </summary>
internal sealed class TextSceneTopology
{
    public IReadOnlyList<TextSceneCell> Cells { get; }
    public IReadOnlyList<OcrTextBlock> UnstructuredBlocks { get; }
    public IReadOnlyDictionary<OcrTextBlock, int> FlowColumns { get; }

    private TextSceneTopology(IReadOnlyList<TextSceneCell> cells, IReadOnlyList<OcrTextBlock> unstructured,
        IReadOnlyDictionary<OcrTextBlock, int> flowColumns)
        => (Cells, UnstructuredBlocks, FlowColumns) = (cells, unstructured, flowColumns);

    private sealed record RowCell(int NodeIndex, List<OcrTextBlock> Blocks);

    public static TextSceneTopology Build(IReadOnlyList<OcrTextBlock> blocks, Bitmap? source)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var valid = blocks.Where(block => !block.Bounds.IsEmpty && !string.IsNullOrWhiteSpace(block.Text)).ToArray();
        var layout = GapTree.Analyze(valid.Select(block => block.Bounds).ToArray());
        var nodeByBlock = new int[valid.Length];
        for (var nodeIndex = 0; nodeIndex < layout.Nodes.Count; nodeIndex++)
            foreach (var index in layout.Nodes[nodeIndex].BlockIndices) nodeByBlock[index] = nodeIndex;
        var rows = layout.Rows.Select(row => row.Select(index => valid[index]).ToArray()).ToArray();
        var rowCells = layout.Rows.Select(row => row.GroupBy(index => nodeByBlock[index])
            .Select(group => new RowCell(group.Key, group.Select(index => valid[index]).ToList()))
            .OrderBy(cell => layout.Nodes[cell.NodeIndex].Left).ToArray()).ToArray();
        var cellDecorations = new Dictionary<RowCell, PixelRect>();
        if (source is not null)
            foreach (var cells in rowCells)
            {
                if (cells.Length == 0) continue;
                var first = cells[0];
                var peers = rowCells.SelectMany(other => other).Where(other => other.NodeIndex == first.NodeIndex)
                    .Select(other => other.Blocks).ToArray();
                if (TryRepeatedDecoration(source, first.Blocks, peers, out var decoration))
                    cellDecorations[first] = decoration;
            }
        bool HasOnePhysicalLabel(RowCell cell) => cell.Blocks.Count == 1
            || cellDecorations.TryGetValue(cell, out var decoration)
                && cell.Blocks.Count(block => !IsDecorationBlock(block, decoration)) == 1;
        // A whitespace column is not proof of a table: two-column articles also
        // contain aligned rows. Repeated categorical cells or a numeric column
        // provide additional grid evidence. Otherwise keep column-local prose.
        bool IsGridColumn(int nodeIndex)
        {
            var values = rowCells.SelectMany(cells => cells).Where(cell => cell.NodeIndex == nodeIndex)
                .Select(cell => string.Join(' ', cell.Blocks.Select(block => block.Text.Trim()))).ToArray();
            if (values.Length < 2) return false;
            bool Numeric(string value) => value.Any(char.IsDigit) && !value.Any(char.IsLetter);
            return values.All(Numeric) || values.Length >= 3 && values.Skip(1).All(Numeric)
                || values.Where(value => !value.TrimEnd().EndsWith('.') && !value.TrimEnd().EndsWith('。'))
                    .GroupBy(value => value, StringComparer.Ordinal).Any(group => group.Count() >= 2);
        }
        var gridColumns = Enumerable.Range(0, layout.Nodes.Count).Where(IsGridColumn).ToHashSet();
        var decoratedRows = rowCells.Select(cells => cells.Length == 1
            && cellDecorations.ContainsKey(cells[0])).ToArray();
        var repeated = rowCells.Select(cells => cells.Count(cell =>
            layout.Nodes[cell.NodeIndex].LastRow > layout.Nodes[cell.NodeIndex].FirstRow) >= 2
            && cells.Any(cell => gridColumns.Contains(cell.NodeIndex))).ToArray();
        // A GapTree row is an overlapping horizontal band, not a detector baseline.
        // It can contain two wrapped prose lines whose OCR boxes overlap. Preserve
        // those original blocks for column-local flow instead of joining their text
        // in the band's left-to-right order. Only proven decoration may accompany
        // the single label of a physical display cell.
        var structured = rowCells.Select((cells, index) => cells.All(HasOnePhysicalLabel)
            && (repeated[index] || decoratedRows[index]
            || cells.Length >= 3 && cells.All(cell => layout.Nodes[cell.NodeIndex].FirstRow
                == layout.Nodes[cell.NodeIndex].LastRow))).ToArray();
        var used = new HashSet<OcrTextBlock>(ReferenceEqualityComparer.Instance);
        var output = new List<TextSceneCell>();
        for (var rowIndex = 0; rowIndex < rowCells.Length; rowIndex++)
        {
            if (!structured[rowIndex]) continue;
            var cells = rowCells[rowIndex];
            var rowBounds = Union(rows[rowIndex].Select(block => block.Bounds));
            var top = Math.Max(0, rowBounds.Top);
            var bottom = Math.Min(source?.Height ?? rowBounds.Bottom, rowBounds.Bottom);
            // Use the row band produced by GapTree; do not guess a baseline or stretch into
            // another row. Original boxes are retained separately in immutable source slots.
            for (var column = 0; column < cells.Length; column++)
            {
                var rowCell = cells[column];
                var cell = rowCell.Blocks;
                var node = layout.Nodes[rowCell.NodeIndex];
                var occupied = Union(cell.Select(block => block.Bounds));
                // GapTree locates the actual column ink edges. Only the free interval between
                // neighboring nodes is split for display space; source ink is never repartitioned.
                var right = column + 1 < cells.Length
                    ? (node.Right + layout.Nodes[cells[column + 1].NodeIndex].Left) / 2
                    : source?.Width ?? node.Right;
                right = Math.Max(occupied.Right, right);
                var bounds = new PixelRect(occupied.Left, top, Math.Max(1, right - occupied.Left), Math.Max(1, bottom - top));
                var protectedAreas = new List<PixelRect>();
                if (cellDecorations.TryGetValue(rowCell, out var decoration))
                    protectedAreas.Add(decoration);
                var textLeft = Math.Max(occupied.Left, protectedAreas.Select(area => area.Right + 1).DefaultIfEmpty(occupied.Left).Max());
                var content = cell.Where(block => !protectedAreas.Any(area => IsDecorationBlock(block, area))).ToArray();
                if (content.Length != 1) continue;
                var slots = cell.Select((block, index) => new TextSceneSourceSlot($"s{rowIndex}-{column}-{index}",
                    Snapshot(block), Clip(block.Bounds, new(textLeft, top, right - textLeft, bottom - top)),
                    !content.Contains(block))).ToArray();
                foreach (var block in cell) used.Add(block);
                var textBounds = new PixelRect(textLeft, Math.Max(top, occupied.Top), Math.Max(1, right - textLeft),
                    Math.Max(1, bottom - Math.Max(top, occupied.Top)));
                var normalized = Combine(content, textLeft);
                var kind = repeated[rowIndex] || decoratedRows[rowIndex]
                    ? TextSceneContainerKind.RepeatedRow : TextSceneContainerKind.HorizontalRow;
                output.Add(new(normalized, new($"cell-{rowIndex}-{column}", kind, bounds, textBounds,
                    rowIndex, column, Array.AsReadOnly(protectedAreas.ToArray())), Array.AsReadOnly(slots)));
            }
        }
        var flows = new Dictionary<OcrTextBlock, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < valid.Length; index++) flows[valid[index]] = nodeByBlock[index];
        return new(Array.AsReadOnly(output.ToArray()), Array.AsReadOnly(layout.OrderedIndices.Select(index => valid[index])
            .Where(block => !used.Contains(block)).ToArray()), flows);
    }

    public static OcrTextBlock Snapshot(OcrTextBlock block) => block with
    {
        Words = Array.AsReadOnly(block.Words.Select(Snapshot).ToArray()),
        PrimaryRecognitionWords = Array.AsReadOnly(block.PrimaryRecognitionWords.Select(Snapshot).ToArray()),
    };

    private static OcrWord Snapshot(OcrWord word) => word with
    {
        RecognitionWords = Array.AsReadOnly(word.RecognitionWords.Select(Snapshot).ToArray()),
        NativeWhitespaceRepair = word.NativeWhitespaceRepair is { } repair ? repair with {
            Words = Array.AsReadOnly(repair.Words.Select(Snapshot).ToArray()) } : null,
    };

    private static OcrTextBlock Combine(IReadOnlyList<OcrTextBlock> blocks, double textLeft)
    {
        var ordered = blocks.OrderBy(block => block.Bounds.Left).ToArray();
        var bounds = Union(ordered.Select(block => block.Bounds));
        bounds = new(Math.Max(bounds.Left, textLeft), bounds.Top, bounds.Right - Math.Max(bounds.Left, textLeft), bounds.Height);
        var words = ordered.SelectMany(block => block.Words.Count > 0 ? block.Words : [new OcrWord(block.Text, block.Bounds)])
            .Select(word => word with { Bounds = Clip(word.Bounds, bounds) }).Where(word => !word.Bounds.IsEmpty).ToArray();
        // Keep the independent label intact, including mixed scripts and letter-bearing
        // prefixes such as "¡An". Proven decoration and raw parents remain in source slots.
        return new(string.Join(" ", ordered.Select(block => block.Text.Trim())), bounds, Array.AsReadOnly(words))
        { SelectionBounds = ordered.Select(block => block.SelectionBounds).FirstOrDefault(value => value.HasValue) };
    }

    private static bool TryRepeatedDecoration(Bitmap source, IReadOnlyList<OcrTextBlock> cell,
        IReadOnlyList<List<OcrTextBlock>> peers, out PixelRect decoration)
    {
        decoration = default;
        var area = Union(cell.Select(block => block.Bounds));
        if (!TryColoredIsland(source, area, out var own, out var ownColor)) return false;
        var confirmed = peers.Any(other => !ReferenceEquals(other, cell)
            && Math.Abs(Union(other.Select(block => block.Bounds)).Top - area.Top) > area.Height * .5
            && TryColoredIsland(source, Union(other.Select(block => block.Bounds)), out var candidate, out var color)
            && Math.Abs(candidate.Left - own.Left) <= 2 && Math.Abs(candidate.Width - own.Width) <= 2
            && Math.Abs(candidate.Height - own.Height) <= 2 && ColorDistance(ownColor, color) < 32);
        if (!confirmed) return false;
        decoration = own;
        return true;
    }

    private static bool TryColoredIsland(Bitmap source, PixelRect area, out PixelRect island, out Color color)
    {
        island = default;
        color = default;
        var left = Math.Clamp((int)Math.Floor(area.Left - area.Height * .7), 0, source.Width);
        var right = Math.Clamp((int)Math.Ceiling(area.Left + area.Height * 1.6), left, source.Width);
        var top = Math.Clamp((int)Math.Floor(area.Top), 0, source.Height);
        var bottom = Math.Clamp((int)Math.Ceiling(area.Bottom), top, source.Height);
        var pixels = new List<(int X, int Y, Color Color)>();
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var pixel = source.GetPixel(x, y);
            if (Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) - Math.Min(pixel.R, Math.Min(pixel.G, pixel.B)) >= 48)
                pixels.Add((x, y, pixel));
        }
        if (pixels.Count == 0) return false;
        var minX = pixels.Min(pixel => pixel.X); var maxX = pixels.Max(pixel => pixel.X);
        var minY = pixels.Min(pixel => pixel.Y); var maxY = pixels.Max(pixel => pixel.Y);
        var width = maxX - minX + 1; var height = maxY - minY + 1;
        // A compact filled, repeated graphic is stronger evidence than an OCR script/score.
        // Colored text remains text: ordinary glyphs neither fill this rectangle nor repeat
        // the same solid island before independently recognized labels on multiple rows.
        if (width < area.Height * .35 || width > area.Height * 1.2 || height < area.Height * .35
            || height > area.Height * 1.2 || pixels.Count < width * height * .65) return false;
        if (maxX >= area.Right - area.Height * .5) return false;
        island = new(minX, minY, width, height);
        color = pixels.GroupBy(pixel => pixel.Color.ToArgb()).OrderByDescending(group => group.Count()).First().First().Color;
        return true;
    }

    private static double ColorDistance(Color first, Color second) => Math.Sqrt(
        Math.Pow(first.R - second.R, 2) + Math.Pow(first.G - second.G, 2) + Math.Pow(first.B - second.B, 2));
    private static bool IsDecorationBlock(OcrTextBlock block, PixelRect area)
        => CenterX(block.Bounds) < area.Right && CenterX(block.Bounds) >= area.Left && block.Bounds.Width <= area.Width * 2;
    private static double CenterX(PixelRect area) => area.Left + area.Width / 2;
    private static PixelRect Clip(PixelRect area, PixelRect boundary)
    {
        var left = Math.Max(area.Left, boundary.Left); var top = Math.Max(area.Top, boundary.Top);
        return new(left, top, Math.Max(0, Math.Min(area.Right, boundary.Right) - left),
            Math.Max(0, Math.Min(area.Bottom, boundary.Bottom) - top));
    }
    private static PixelRect Union(IEnumerable<PixelRect> areas)
    {
        var values = areas.ToArray();
        var left = values.Min(area => area.Left); var top = values.Min(area => area.Top);
        return new(left, top, values.Max(area => area.Right) - left, values.Max(area => area.Bottom) - top);
    }
}
