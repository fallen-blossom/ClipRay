using ClipRay.App.Ocr;
using ClipRay.App.Translation;
using ClipRay.App.Translation.Upstream.Umi;
using ClipRay.Core.Geometry;

internal static class GapTreeTests
{
    public static void Run()
    {
        ColumnsUseSustainedWhitespaceAndPreserveSourceIndices();
        SpanningHeadingPrecedesIndependentColumns();
        RaggedFilenameColumnsKeepIndependentCells();
        ArticleColumnsKeepTheirParagraphContext();
        Check(GapTree.Analyze([]).Nodes.Count == 0, "Empty OCR must have an empty layout.");
        Console.WriteLine("UMI_GAP_TREE_PASSED");
    }

    private static void ColumnsUseSustainedWhitespaceAndPreserveSourceIndices()
    {
        PixelRect[] boxes = [new(200, 50, 50, 20), new(10, 10, 90, 20),
            new(10, 50, 70, 20), new(200, 10, 40, 20)];
        var original = boxes.ToArray();
        var layout = GapTree.Analyze(boxes);
        Check(layout.OrderedIndices.SequenceEqual([1, 2, 3, 0]), "Reading order crossed sustained columns.");
        Check(layout.Rows.Count == 2 && layout.Rows[0].SequenceEqual([1, 3])
            && layout.Rows[1].SequenceEqual([2, 0]), "Horizontal row membership changed.");
        Check(layout.Nodes.Count == 2 && layout.Nodes[0].BlockIndices.SequenceEqual([1, 2])
            && layout.Nodes[1].BlockIndices.SequenceEqual([3, 0]), "Column nodes lost source indices.");
        Check(layout.Cuts.Any(cut => cut.Left == 100 && cut.Right == 200
            && cut.FirstRow == 0 && cut.LastRow == 1), "Shared whitespace was not intersected across rows.");
        Check(boxes.SequenceEqual(original), "Layout analysis mutated original OCR boxes.");
    }

    private static void SpanningHeadingPrecedesIndependentColumns()
    {
        var layout = GapTree.Analyze([new(10, 0, 290, 20), new(10, 40, 90, 20),
            new(200, 40, 100, 20), new(10, 80, 80, 20), new(200, 80, 90, 20)]);
        Check(layout.OrderedIndices.SequenceEqual([0, 1, 3, 2, 4]),
            "A spanning heading broke layout-tree preorder or column reading order.");
        Check(layout.Nodes.Count == 3 && layout.Nodes[0].BlockIndices.SequenceEqual([0]),
            "Spanning content was incorrectly assigned to one column.");
    }

    private static void RaggedFilenameColumnsKeepIndependentCells()
    {
        OcrTextBlock[] blocks = [Line("Project notes.txt", 40, 10, 120), Line("File folder", 400, 10, 100),
            Line("Shared workspace backup", 90, 50, 150), Line("File folder", 450, 50, 90),
            Line("Study notes 中文资料", 50, 90, 150), Line("File folder", 420, 90, 100)];
        var scene = TextSceneTopology.Build(blocks, null);
        Check(scene.Cells.Count == 6 && scene.UnstructuredBlocks.Count == 0,
            "Ragged but separated columns were treated as one paragraph.");
        Check(scene.Cells.All(cell => cell.Container.Kind == TextSceneContainerKind.RepeatedRow),
            "Sustained column nodes were not adapted to repeated physical rows.");
        Check(scene.Cells.Any(cell => cell.TextBlock.Text == "Project notes.txt")
            && scene.Cells.Any(cell => cell.TextBlock.Text == "Study notes 中文资料"),
            "Filenames or mixed-script text were excluded or rewritten.");
        Check(scene.Cells.SelectMany(cell => cell.SourceSlots).Select(slot => slot.SourceBlock.Bounds)
            .OrderBy(area => area.Top).ThenBy(area => area.Left)
            .SequenceEqual(blocks.Select(block => block.Bounds).OrderBy(area => area.Top).ThenBy(area => area.Left)),
            "Scene adaptation changed raw source evidence.");
    }

    private static OcrTextBlock Line(string text, double x, double y, double width)
        => new(text, new(x, y, width, 20), [new(text, new(x, y, width, 20))]);

    private static void ArticleColumnsKeepTheirParagraphContext()
    {
        OcrTextBlock[] blocks = [
            Line("The first column describes how the application", 20, 20, 360),
            Line("keeps its paragraphs together during translation", 20, 44, 360),
            Line("while respecting each physical column boundary.", 20, 68, 350),
            Line("The second column provides a separate explanation", 440, 20, 370),
            Line("with its own complete sentences and reading order", 440, 44, 370),
            Line("so unrelated columns never become one paragraph.", 440, 68, 360),
        ];
        var regions = VisualTextRegionBuilder.Build(blocks);
        Check(regions.Count == 2 && regions.All(region => region.Lines.Count == 3
            && region.SceneContainer is null), "Column evidence fragmented an ordinary article into list cells.");
        Check(regions.All(region => region.Lines.All(line => line.Bounds.Left == region.Lines[0].Bounds.Left)),
            "A prose flow crossed the upstream column boundary.");
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
