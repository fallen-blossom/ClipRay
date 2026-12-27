// Derived from MORT, MIT. Pinned origin and adaptations: SOURCE-EXPLANATION.md.
using System;
using System.Collections.Generic;
using System.Drawing;

namespace ClipRay.App.Translation.Upstream.Mort
{
    /// <summary>Partitions translation view bounds without modifying source or erasure geometry.</summary>
    internal static class OverlayViewPartitioner
    {
        /// <summary>
        /// Returns one view rectangle per input, in input order. Empty dimensions are allowed;
        /// collisions can shrink a view to zero. Inputs are never mutated.
        /// </summary>
        public static IReadOnlyList<Rectangle> Resolve(IReadOnlyList<Rectangle> bounds, IReadOnlyList<bool> headings)
        {
            ArgumentNullException.ThrowIfNull(bounds);
            ArgumentNullException.ThrowIfNull(headings);
            if(bounds.Count != headings.Count)
            {
                throw new ArgumentException("Heading count must match bounds count.", nameof(headings));
            }

            var blocks = new List<Block>(bounds.Count);
            for(int i = 0; i < bounds.Count; i++)
            {
                Rectangle bound = bounds[i];
                if(bound.Width < 0 || bound.Height < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(bounds), "View dimensions must be nonnegative.");
                }
                blocks.Add(new Block { ViewRect = bound, IsHeading = headings[i] });
            }

            ResolveBlockCollisions(blocks);
            var result = new Rectangle[blocks.Count];
            for(int i = 0; i < blocks.Count; i++)
            {
                result[i] = blocks[i].ViewRect;
            }
            return result;
        }

        private sealed class Block
        {
            public Rectangle ViewRect;
            public bool IsHeading;
        }

        private static void ResolveBlockCollisions(List<Block> blocks)
        {
            int maximumIterations = Math.Max(1, blocks.Count * blocks.Count * 4);
            for(int iteration = 0; iteration < maximumIterations; iteration++)
            {
                int firstIndex = -1;
                int secondIndex = -1;
                long largestArea = 0;

                for(int i = 0; i < blocks.Count; i++)
                {
                    for(int j = i + 1; j < blocks.Count; j++)
                    {
                        Rectangle overlap = Rectangle.Intersect(blocks[i].ViewRect, blocks[j].ViewRect);
                        long area = (long)overlap.Width * overlap.Height;
                        if(area > largestArea)
                        {
                            largestArea = area;
                            firstIndex = i;
                            secondIndex = j;
                        }
                    }
                }

                if(firstIndex < 0)
                {
                    return;
                }

                Block first = blocks[firstIndex];
                Block second = blocks[secondIndex];
                bool preserveFirst = first.IsHeading && !second.IsHeading;
                bool preserveSecond = second.IsHeading && !first.IsHeading;

                var vertical = SplitVertically(first.ViewRect, second.ViewRect, preserveFirst, preserveSecond);
                var horizontal = SplitHorizontally(first.ViewRect, second.ViewRect, preserveFirst, preserveSecond);
                if(vertical.Loss <= horizontal.Loss)
                {
                    first.ViewRect = vertical.First;
                    second.ViewRect = vertical.Second;
                }
                else
                {
                    first.ViewRect = horizontal.First;
                    second.ViewRect = horizontal.Second;
                }
            }
        }

        private static (Rectangle First, Rectangle Second, long Loss) SplitVertically(Rectangle first, Rectangle second, bool preserveFirst, bool preserveSecond)
        {
            Rectangle originalFirst = first;
            Rectangle originalSecond = second;
            Rectangle overlap = Rectangle.Intersect(first, second);
            bool firstIsLeft = first.Left + first.Width / 2.0 <= second.Left + second.Width / 2.0;
            int boundary;
            if(firstIsLeft)
            {
                boundary = preserveFirst ? first.Right
                    : preserveSecond ? second.Left
                    : GetWeightedBoundary(overlap.Left, overlap.Right, first, second);
                boundary = Math.Clamp(boundary, overlap.Left, overlap.Right);
                first = Rectangle.FromLTRB(first.Left, first.Top, boundary, first.Bottom);
                second = Rectangle.FromLTRB(boundary, second.Top, second.Right, second.Bottom);
            }
            else
            {
                boundary = preserveFirst ? first.Left
                    : preserveSecond ? second.Right
                    : GetWeightedBoundary(overlap.Left, overlap.Right, second, first);
                boundary = Math.Clamp(boundary, overlap.Left, overlap.Right);
                second = Rectangle.FromLTRB(second.Left, second.Top, boundary, second.Bottom);
                first = Rectangle.FromLTRB(boundary, first.Top, first.Right, first.Bottom);
            }

            return (first, second, GetAreaLoss(originalFirst, originalSecond, first, second));
        }

        private static (Rectangle First, Rectangle Second, long Loss) SplitHorizontally(Rectangle first, Rectangle second, bool preserveFirst, bool preserveSecond)
        {
            Rectangle originalFirst = first;
            Rectangle originalSecond = second;
            Rectangle overlap = Rectangle.Intersect(first, second);
            bool firstIsTop = first.Top + first.Height / 2.0 <= second.Top + second.Height / 2.0;
            int boundary;
            if(firstIsTop)
            {
                boundary = preserveFirst ? first.Bottom
                    : preserveSecond ? second.Top
                    : GetWeightedBoundary(overlap.Top, overlap.Bottom, first, second);
                boundary = Math.Clamp(boundary, overlap.Top, overlap.Bottom);
                first = Rectangle.FromLTRB(first.Left, first.Top, first.Right, boundary);
                second = Rectangle.FromLTRB(second.Left, boundary, second.Right, second.Bottom);
            }
            else
            {
                boundary = preserveFirst ? first.Top
                    : preserveSecond ? second.Bottom
                    : GetWeightedBoundary(overlap.Top, overlap.Bottom, second, first);
                boundary = Math.Clamp(boundary, overlap.Top, overlap.Bottom);
                second = Rectangle.FromLTRB(second.Left, second.Top, second.Right, boundary);
                first = Rectangle.FromLTRB(first.Left, boundary, first.Right, first.Bottom);
            }

            return (first, second, GetAreaLoss(originalFirst, originalSecond, first, second));
        }

        private static int GetWeightedBoundary(int start, int end, Rectangle leading, Rectangle trailing)
        {
            long leadingArea = Math.Max(1L, (long)leading.Width * leading.Height);
            long trailingArea = Math.Max(1L, (long)trailing.Width * trailing.Height);
            double leadingShare = leadingArea / (double)(leadingArea + trailingArea);
            return start + (int)Math.Round((end - start) * leadingShare);
        }

        private static long GetAreaLoss(Rectangle originalFirst, Rectangle originalSecond, Rectangle first, Rectangle second)
        {
            long originalArea = (long)originalFirst.Width * originalFirst.Height
                + (long)originalSecond.Width * originalSecond.Height;
            long remainingArea = (long)first.Width * first.Height
                + (long)second.Width * second.Height;
            return Math.Max(0, originalArea - remainingArea);
        }
    }
}
