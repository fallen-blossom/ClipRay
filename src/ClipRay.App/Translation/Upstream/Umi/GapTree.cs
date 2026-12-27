// Deterministic C# port of Umi-OCR GapTree, MIT, Copyright (c) 2023 hiroi-sora.
// Pinned source, algorithm mapping, and adapter boundaries: SOURCE-EXPLANATION.md.
using ClipRay.Core.Geometry;

namespace ClipRay.App.Translation.Upstream.Umi;

internal readonly record struct GapTreeCut(double Left, double Right, int FirstRow, int LastRow);

internal sealed record GapTreeNode(double Left, double Right, int FirstRow, int LastRow,
    IReadOnlyList<int> BlockIndices);

internal sealed record GapTreeLayout(IReadOnlyList<int> OrderedIndices,
    IReadOnlyList<IReadOnlyList<int>> Rows, IReadOnlyList<GapTreeCut> Cuts,
    IReadOnlyList<GapTreeNode> Nodes);

/// <summary>
/// Orders OCR boxes and finds column regions from whitespace sustained across rows.
/// Rows are overlapping horizontal bands; nodes are layout regions, not semantic UI cells.
/// </summary>
internal static class GapTree
{
    private sealed record Unit(PixelRect Bounds, int Index);
    private readonly record struct Gap(double Left, double Right, int FirstRow);
    private sealed class Node(double left, double right, int firstRow, int lastRow)
    {
        public double Left = left;
        public double Right = right;
        public int FirstRow = firstRow;
        public int LastRow = lastRow;
        public List<Unit> Units = [];
        public List<Node> Children = [];
    }

    public static GapTreeLayout Analyze(IReadOnlyList<PixelRect> bounds)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        if (bounds.Count == 0) return new([], [], [], []);
        for (var i = 0; i < bounds.Count; i++)
        {
            var value = bounds[i];
            if (value.IsEmpty || !double.IsFinite(value.Left) || !double.IsFinite(value.Top)
                || !double.IsFinite(value.Right) || !double.IsFinite(value.Bottom))
                throw new ArgumentOutOfRangeException(nameof(bounds), "GapTree requires finite, positive OCR boxes.");
        }

        // _get_units: preserve original indices and Python's stable top-to-bottom sort.
        var units = bounds.Select((area, index) => new Unit(area, index))
            .OrderBy(unit => unit.Bounds.Top).ToList();
        var pageLeft = bounds.Min(area => area.Left);
        var pageRight = Math.Max(-1, bounds.Max(area => area.Right));
        var (cuts, rows) = GetCutsRows(units, pageLeft, pageRight);
        var root = GetLayoutTree(cuts, rows);
        var nodes = PreorderTraversal(root);
        var ordered = nodes.SelectMany(node => node.Units.Select(unit => unit.Index)).ToArray();
        return new(Array.AsReadOnly(ordered),
            Array.AsReadOnly(rows.Select(row => (IReadOnlyList<int>)Array.AsReadOnly(
                row.Select(unit => unit.Index).ToArray())).ToArray()),
            Array.AsReadOnly(cuts.ToArray()),
            Array.AsReadOnly(nodes.Where(node => node.Units.Count > 0).Select(node => new GapTreeNode(
                node.Left, node.Right, node.FirstRow, node.LastRow,
                Array.AsReadOnly(node.Units.Select(unit => unit.Index).ToArray()))).ToArray()));
    }

    // _get_cuts_rows.update_gaps: intersect existing gaps with this row's gaps;
    // retain their original start row, and finish gaps no longer continued.
    private static (List<Gap> Current, List<Gap> Removed) UpdateGaps(List<Gap> first, List<Gap> second)
    {
        var firstFlags = Enumerable.Repeat(true, first.Count).ToArray();
        var secondFlags = Enumerable.Repeat(true, second.Count).ToArray();
        var current = new List<Gap>();
        for (var i = 0; i < first.Count; i++)
        for (var j = 0; j < second.Count; j++)
        {
            var left = Math.Max(first[i].Left, second[j].Left);
            var right = Math.Min(first[i].Right, second[j].Right);
            if (left <= right)
            {
                current.Add(new(left, right, first[i].FirstRow));
                firstFlags[i] = false;
                secondFlags[j] = false;
            }
        }
        for (var i = 0; i < second.Count; i++)
            if (secondFlags[i]) current.Add(second[i]);
        var removed = new List<Gap>();
        for (var i = 0; i < first.Count; i++)
            if (firstFlags[i]) removed.Add(first[i]);
        return (current, removed);
    }

    private static (List<GapTreeCut> Cuts, List<List<Unit>> Rows) GetCutsRows(
        List<Unit> units, double pageLeft, double pageRight)
    {
        pageLeft -= 1;
        pageRight += 1;
        var rows = new List<List<Unit>>();
        var completedCuts = new List<GapTreeCut>();
        var gaps = new List<Gap>();
        var rowIndex = 0;
        var unitIndex = 0;
        while (unitIndex < units.Count)
        {
            var unit = units[unitIndex];
            var bottom = unit.Bounds.Bottom;
            var row = new List<Unit> { unit };
            for (var i = unitIndex + 1; i < units.Count; i++)
            {
                var next = units[i];
                if (next.Bounds.Top > bottom) break;
                row.Add(next);
                unitIndex = i;
            }
            row = row.OrderBy(item => item.Bounds.Left).ThenBy(item => item.Bounds.Right).ToList();
            var rowGaps = new List<Gap>();
            var searchStart = pageLeft;
            foreach (var item in row)
            {
                if (item.Bounds.Left > searchStart)
                    rowGaps.Add(new(searchStart, item.Bounds.Left, rowIndex));
                if (item.Bounds.Right > searchStart) searchStart = item.Bounds.Right;
            }
            rowGaps.Add(new(searchStart, pageRight, rowIndex));
            var (current, removed) = UpdateGaps(gaps, rowGaps);
            gaps = current;
            foreach (var gap in removed)
                completedCuts.Add(new(gap.Left, gap.Right, gap.FirstRow, rowIndex - 1));
            rows.Add(row);
            unitIndex++;
            rowIndex++;
        }
        foreach (var gap in gaps)
            completedCuts.Add(new(gap.Left, gap.Right, gap.FirstRow, rows.Count - 1));
        return (completedCuts.OrderBy(cut => cut.Left).ToList(), rows);
    }

    private static Node GetLayoutTree(List<GapTreeCut> cuts, List<List<Unit>> rows)
    {
        var rowGaps = rows.Select(_ => new List<(double Left, double Right)>()).ToArray();
        foreach (var cut in cuts)
        for (var row = cut.FirstRow; row <= cut.LastRow; row++)
            rowGaps[row].Add((cut.Left, cut.Right));

        var root = new Node(cuts[0].Left - 1, cuts[^1].Right + 1, -1, -1);
        var completedNodes = new List<Node> { root };
        var currentNodes = new List<Node>();

        void Complete(Node node)
        {
            var nodeRight = node.Right - 2;
            var candidates = new List<Node>();
            var maximumRow = -2;
            foreach (var completed in completedNodes)
            {
                if (nodeRight < completed.Left || nodeRight > completed.Right + 0.0001) continue;
                if (completed.LastRow >= node.FirstRow) continue;
                if (completed.LastRow > maximumRow)
                {
                    maximumRow = completed.LastRow;
                    candidates = [completed];
                    continue;
                }
                if (completed.LastRow == maximumRow) candidates.Add(completed);
            }
            var parent = candidates.OrderByDescending(candidate => candidate.Right).First();
            parent.Children.Add(node);
            completedNodes.Add(node);
        }

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            var gaps = rowGaps[rowIndex];
            var unitIndex = 0;
            var gapIndex = 0;
            var nextNodes = new List<Node>();
            foreach (var node in currentNodes)
            {
                var leftContinues = false;
                var rightContinues = false;
                var finished = false;
                foreach (var gap in gaps)
                {
                    if (gap.Right == node.Left) leftContinues = true;
                    if (gap.Left == node.Right) rightContinues = true;
                    if (node.Left < gap.Left && gap.Left < node.Right
                        || node.Left < gap.Right && gap.Right < node.Right)
                    {
                        finished = true;
                        break;
                    }
                }
                if (!leftContinues || !rightContinues) finished = true;
                if (finished) Complete(node);
                else
                {
                    node.LastRow = rowIndex;
                    nextNodes.Add(node);
                }
            }
            currentNodes = nextNodes;

            while (unitIndex < row.Count)
            {
                var unit = row[unitIndex];
                var left = gaps[gapIndex].Right;
                var right = gaps[gapIndex + 1].Left;
                if (unit.Bounds.Left + 0.0001 > right)
                {
                    gapIndex++;
                    continue;
                }
                var existing = currentNodes.FirstOrDefault(node => node.Left == left && node.Right == right);
                if (existing is not null) existing.Units.Add(unit);
                else
                {
                    var node = new Node(left, right, rowIndex, rowIndex);
                    node.Units.Add(unit);
                    currentNodes.Add(node);
                }
                unitIndex++;
            }
        }
        foreach (var node in currentNodes) Complete(node);
        foreach (var node in completedNodes)
        {
            node.Children = node.Children.OrderBy(child => child.Left).ToList();
            node.Units = node.Units.OrderBy(unit => unit.Bounds.Top).ToList();
        }
        return root;
    }

    private static List<Node> PreorderTraversal(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        var result = new List<Node>();
        while (stack.TryPop(out var node))
        {
            result.Add(node);
            for (var i = node.Children.Count - 1; i >= 0; i--) stack.Push(node.Children[i]);
        }
        return result;
    }
}
