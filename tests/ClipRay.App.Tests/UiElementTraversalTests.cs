using System.Drawing;
using ClipRay.App.Overlay;
using ClipRay.Core.Geometry;

internal static class UiElementTraversalTests
{
    private sealed class Node(PixelRect? bounds)
    {
        internal PixelRect? Bounds = bounds;
        internal Node? Child;
        internal Node? Next;
        internal bool Unavailable;
    }

    internal static void Run()
    {
        PrefersNarrowerSiblingAndItsDescendant();
        FindsControlsInOverlappingShells();
        PreservesProviderOrderForGenuineRefinement();
        KeepsAvailableCandidatesAfterProviderFailure();
        BoundsNodeAndDepthBudget();
    }

    private static void PrefersNarrowerSiblingAndItsDescendant()
    {
        var windowBounds = new PixelRect(0, 0, 100, 100);
        var paneBounds = new PixelRect(10, 10, 70, 70);
        var controlBounds = new PixelRect(20, 20, 20, 10);
        var root = new Node(windowBounds)
        {
            Child = new Node(windowBounds)
            {
                Next = new Node(paneBounds) { Child = new Node(controlBounds) }
            }
        };

        CheckSequence(Collect(root), controlBounds, paneBounds, windowBounds);
    }

    private static void FindsControlsInOverlappingShells()
    {
        var windowBounds = new PixelRect(0, 0, 100, 100);
        var controlBounds = new PixelRect(20, 20, 20, 10);
        var root = new Node(windowBounds)
        {
            Child = new Node(windowBounds)
            {
                Next = new Node(windowBounds) { Child = new Node(controlBounds) }
            }
        };

        CheckSequence(Collect(root), controlBounds, windowBounds, windowBounds);
    }

    private static void KeepsAvailableCandidatesAfterProviderFailure()
    {
        var windowBounds = new PixelRect(0, 0, 100, 100);
        var controlBounds = new PixelRect(20, 20, 20, 10);
        var root = new Node(windowBounds)
        {
            Child = new Node(windowBounds)
            {
                Unavailable = true,
                Next = new Node(controlBounds)
                {
                    Child = new Node(controlBounds) { Unavailable = true }
                }
            }
        };

        CheckSequence(Collect(root), controlBounds, windowBounds);
    }

    private static void PreservesProviderOrderForGenuineRefinement()
    {
        var windowBounds = new PixelRect(0, 0, 100, 100);
        var controlBounds = new PixelRect(20, 20, 20, 10);
        var root = new Node(windowBounds)
        {
            Child = new Node(controlBounds)
            {
                Next = new Node(new PixelRect(24, 24, 2, 2))
            }
        };

        CheckSequence(Collect(root), controlBounds, windowBounds);
    }

    private static void BoundsNodeAndDepthBudget()
    {
        var windowBounds = new PixelRect(0, 0, 100, 100);
        var root = new Node(windowBounds);
        var current = root;
        for (var index = 0; index < 100; index++)
        {
            current.Child = new Node(windowBounds);
            current = current.Child;
        }

        var inspected = 0;
        var result = UiAutomationSnapCandidateSource.CollectHierarchy(root, new Point(25, 25),
            node => node.Child, node => node.Next, node => { inspected++; return node.Bounds; }, nodeBudget: 8, depthBudget: 3);
        if (inspected != 4 || result.Count != 4) throw new Exception("Traversal exceeded depth budget or lost the available path.");

        current = root.Child!;
        for (var index = 0; index < 100; index++)
        {
            current.Next = new Node(windowBounds);
            current = current.Next;
        }

        inspected = 0;
        UiAutomationSnapCandidateSource.CollectHierarchy(root, new Point(25, 25),
            node => node.Child, node => node.Next, node => { inspected++; return node.Bounds; }, nodeBudget: 8, depthBudget: 3);
        if (inspected != 9) throw new Exception("Traversal did not enforce the shared sibling/descendant node budget.");
    }

    private static IReadOnlyList<PixelRect> Collect(Node root) => UiAutomationSnapCandidateSource.CollectHierarchy(
        root, new Point(25, 25), node => node.Child, node => node.Next,
        node => node.Unavailable ? throw new InvalidOperationException("Provider element became unavailable.") : node.Bounds);

    private static void CheckSequence(IReadOnlyList<PixelRect> actual, params PixelRect[] expected)
    {
        if (!actual.SequenceEqual(expected))
        {
            throw new Exception($"Unexpected UIA hierarchy: {string.Join(", ", actual)}");
        }
    }
}
