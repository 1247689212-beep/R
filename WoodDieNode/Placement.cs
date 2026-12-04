using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace WoodDieNode
{
    internal sealed class CutCurve
    {
        internal Curve Geometry;
        internal bool BlackCut, Selected, Editable, PreviouslyCut, PureGreen;
        internal bool Engraving = false;
        internal string PartKey = null;
        internal double[] PriorWidths = new double[0];
        internal object BlockGroup;
    }

    internal sealed class Node
    {
        internal Point3d Center;
        internal GapSpan[] Spans;
        internal double WidthMm;
        internal object Pair;
        internal bool Included = true;
    }

    internal struct GapSpan
    {
        internal CutCurve Cut;
        internal double Start, End;
    }

    internal sealed partial class Placement : IDisposable
    {
        private sealed class Piece
        {
            internal CutCurve Cut;
            internal Curve Geometry;
            internal double Offset, Length;
            internal int Component;
            internal bool Line, Round;
            internal Arc Arc;
            internal End Start, Finish;
        }

        private sealed class End
        {
            internal Piece Piece;
            internal Point3d Point;
            internal Vector3d Inward;
            internal bool AtStart;
            internal int Contacts;
            internal End Neighbor, Smooth, Gap;
            internal End DraftingSeam;
            internal readonly List<End> Touching = new List<End>();
            internal End Other { get { return AtStart ? Piece.Finish : Piece.Start; } }
        }

        private const double MinimumStraight = 1.8;
        private const double MinimumBend = 6;
        private const double CornerMargin = 0.65;
        private const double ObstacleClearance = 0.65;
        private const double MinimumRadius = 2.5;
        private const double Pitch = 24;
        private const double SmoothDirection = 0.99939; // About two degrees.
        private const double ExistingGapDirection = 0.94; // Includes gentle arcs.

        private readonly double mm, widthMm, width, join, accuracy, minimumSegment;
        private readonly bool reinforceWood, greenEngraving;
        private readonly bool manufacturingRules;
        private readonly List<Piece> pieces = new List<Piece>();
        private readonly List<End> ends = new List<End>();
        private readonly List<Curve> obstacles = new List<Curve>();
        private readonly HashSet<Curve> greenLines = new HashSet<Curve>();
        private readonly HashSet<Curve> engravingLines = new HashSet<Curve>();
        private readonly RTree obstacleIndex = new RTree();
        private readonly RTree endpointIndex = new RTree();
        private readonly HashSet<object> completedBlocks = new HashSet<object>();
        private readonly HashSet<Piece> referencePieces = new HashSet<Piece>();
        private int[] parent;
        private bool[] completed;
        internal int CompletedContours { get; private set; }
        internal int ReferenceParts { get; private set; }
        internal int RecoveredOutlines { get; private set; }
        internal int RotatedCircles { get; private set; }
        internal int BlockedCircles { get; private set; }
        internal int UnresolvedContours { get; private set; }
        internal int IgnoredMicroSegments { get; private set; }
        internal int LongestFallbacks { get; private set; }
        internal double Accuracy { get { return accuracy; } }

        internal Placement(double mm, double widthMm, double tolerance, bool reinforceWood = false,
            bool greenEngraving = false)
            : this(mm, widthMm, tolerance, reinforceWood, greenEngraving, false)
        { }

        internal Placement(double mm, double widthMm, double tolerance, bool reinforceWood,
            bool greenEngraving, bool manufacturingRules)
        {
            this.mm = mm;
            this.widthMm = widthMm;
            this.reinforceWood = reinforceWood;
            this.greenEngraving = greenEngraving;
            this.manufacturingRules = manufacturingRules;
            width = widthMm * mm;
            accuracy = 0.0001 * mm;
            join = Math.Max(0.003 * mm, Math.Min(tolerance, 0.02 * mm));
            minimumSegment = Math.Max(accuracy, Math.Min(tolerance, join));
        }

        internal List<Node> Plan(IEnumerable<CutCurve> curves)
        {
            foreach (CutCurve cut in curves) Add(cut);
            parent = Enumerable.Range(0, pieces.Count).ToArray();
            completed = new bool[pieces.Count];
            Connect();
            FindOutlines();

            var results = new List<Node>();
            if (manufacturingRules)
            {
                PlanManufacturingNodes(results);
                return results;
            }
            PlanReferenceParts(results);
            PlanOutlineFeatures(results);
            var openNodes = new List<Node>();
            var visited = new HashSet<Piece>();
            foreach (End end in ends)
                if (end.Smooth == null || !IsUnprocessed(end.Smooth.Piece))
                    PlanRun(end, visited, openNodes);
            foreach (End end in ends) PlanRun(end, visited, openNodes);
            AddOpenNodesWithinBudget(openNodes, results);
            return results;
        }

        private void AddOpenNodesWithinBudget(List<Node> proposals, List<Node> results)
        {
            var partByCurve = new Dictionary<CutCurve, int>();
            var bounds = new Dictionary<int, BoundingBox>();
            var closedComponents = new HashSet<int>();
            foreach (Piece piece in pieces)
            {
                int component = Find(piece.Component);
                if (outlineByPiece.ContainsKey(piece)) closedComponents.Add(component);
                if (interiorPieces.Contains(piece)) continue;
                partByCurve[piece.Cut] = component;
                BoundingBox box;
                if (!bounds.TryGetValue(component, out box)) box = BoundingBox.Empty;
                box.Union(piece.Geometry.GetBoundingBox(true));
                bounds[component] = box;
            }
            foreach (var group in proposals.GroupBy(node => partByCurve[node.Spans[0].Cut]))
            {
                if (closedComponents.Contains(group.Key)) continue;
                BoundingBox box = bounds[group.Key];
                int limit = Math.Max(box.Diagonal.X, Math.Max(box.Diagonal.Y, box.Diagonal.Z)) <= 15 * mm + accuracy
                    ? 3 : 4;
                if (group.Count() <= limit) results.AddRange(group);
                else UnresolvedContours++;
            }
        }

        private void Add(CutCurve cut)
        {
            if (!cut.BlackCut || !cut.Geometry.IsPlanar(join))
            {
                IndexObstacle(cut.Geometry);
                if (cut.PureGreen) greenLines.Add(cut.Geometry);
                if (cut.Engraving) engravingLines.Add(cut.Geometry);
                return;
            }

            Curve[] segments = Separate(cut.Geometry);
            double offset = 0;
            foreach (Curve segment in segments)
            {
                double length = segment.GetLength();
                if (length <= accuracy || (!segment.IsClosed && length <= minimumSegment))
                {
                    IgnoredMicroSegments++;
                    offset += length;
                    segment.Dispose();
                    continue;
                }

                var piece = new Piece {
                    Cut = cut, Geometry = segment, Offset = offset, Length = length,
                    Component = pieces.Count, Line = segment.IsLinear(accuracy)
                };
                piece.Round = !piece.Line && segment.TryGetArc(out piece.Arc, accuracy);
                piece.Start = MakeEnd(piece, true);
                piece.Finish = MakeEnd(piece, false);
                pieces.Add(piece);
                IndexObstacle(segment);
                offset += length;
            }
        }

        private static Curve[] Separate(Curve curve)
        {
            Curve[] segments = curve.DuplicateSegments();
            if (segments != null && segments.Length != 0)
            {
                var flattened = new List<Curve>();
                foreach (Curve segment in segments)
                {
                    if (!(segment is PolyCurve))
                    {
                        flattened.Add(segment);
                        continue;
                    }
                    using (segment) flattened.AddRange(Separate(segment));
                }
                return flattened.ToArray();
            }

            var breaks = new List<double>();
            double start = curve.Domain.T0;
            double at;
            while (curve.GetNextDiscontinuity(Continuity.G1_continuous, start, curve.Domain.T1, out at)
                && at > start && at < curve.Domain.T1)
            {
                breaks.Add(at);
                start = at;
            }
            if (breaks.Count != 0)
            {
                segments = curve.Split(breaks);
                if (segments != null && segments.Length != 0) return segments;
            }
            return new[] { curve.DuplicateCurve() };
        }

        private End MakeEnd(Piece piece, bool start)
        {
            var end = new End {
                Piece = piece, AtStart = start,
                Point = start ? piece.Geometry.PointAtStart : piece.Geometry.PointAtEnd,
                Inward = start ? piece.Geometry.TangentAtStart : -piece.Geometry.TangentAtEnd
            };
            end.Inward.Unitize();
            endpointIndex.Insert(end.Point, ends.Count);
            ends.Add(end);
            return end;
        }

        private void IndexObstacle(Curve curve)
        {
            BoundingBox box = curve.GetBoundingBox(false);
            if (!box.IsValid) return;
            obstacleIndex.Insert(box, obstacles.Count);
            obstacles.Add(curve);
        }

        private void Connect()
        {
            var nearby = new List<int>();
            foreach (End end in ends)
            {
                nearby.Clear();
                endpointIndex.Search(new Sphere(end.Point, join), (s, e) => nearby.Add(e.Id));
                foreach (int id in nearby)
                {
                    End candidate = ends[id];
                    if (candidate == end || candidate.Point.DistanceTo(end.Point) > join) continue;
                    end.Contacts++;
                    end.Neighbor = candidate;
                    end.Touching.Add(candidate);
                    Union(end.Piece.Component, candidate.Piece.Component);
                }
            }

            foreach (End end in ends)
            {
                End neighbor = end.Neighbor;
                if (end.Contacts == 1 && neighbor.Contacts == 1 && CanFollow(end, neighbor))
                    end.Smooth = neighbor;

                if (end.Contacts != 0) continue;
                nearby.Clear();
                double best = Math.Max(.49, end.Piece.Cut.PriorWidths.DefaultIfEmpty(0).Max() + .04) * mm;
                endpointIndex.Search(new Sphere(end.Point, best), (s, e) => nearby.Add(e.Id));
                foreach (int id in nearby)
                {
                    End candidate = ends[id];
                    double distance = end.Point.DistanceTo(candidate.Point);
                    if (candidate.Contacts != 0 || distance >= best) continue;
                    double length = distance / mm;
                    if ((length < .27 || length >= .49) && (!end.Piece.Cut.PriorWidths.Any(w => Math.Abs(w - length) <= .04) ||
                        !candidate.Piece.Cut.PriorWidths.Any(w => Math.Abs(w - length) <= .04))) continue;
                    Vector3d across = (candidate.Point - end.Point) / distance;
                    if (across * end.Inward > -ExistingGapDirection ||
                        across * candidate.Inward < ExistingGapDirection) continue;
                    end.Gap = candidate;
                    best = distance;
                }
            }

            foreach (End end in ends)
                if (end.Gap != null && end.Gap.Gap == end)
                    Union(end.Piece.Component, end.Gap.Piece.Component);
            FindDraftingSeams(nearby);
            foreach (End end in ends)
            {
                if (!end.Piece.Cut.PreviouslyCut && (end.Gap == null || end.Gap.Gap != end)) continue;
                int component = Find(end.Piece.Component);
                if (!completed[component]) CompletedContours++;
                completed[component] = true;
                object group = end.Piece.Cut.BlockGroup;
                if (group != null) completedBlocks.Add(group);
            }
        }

        private void FindDraftingSeams(List<int> nearby)
        {
            double maximum = 0.27 * mm;
            foreach (End end in ends)
            {
                if (end.Contacts != 0 || (end.Gap != null && end.Gap.Gap == end)) continue;
                nearby.Clear();
                endpointIndex.Search(new Sphere(end.Point, maximum), (s, e) => nearby.Add(e.Id));
                double best = maximum, next = maximum;
                End closest = null;
                foreach (int id in nearby)
                {
                    End candidate = ends[id];
                    if (end == candidate || candidate.Contacts != 0 ||
                        (candidate.Gap != null && candidate.Gap.Gap == candidate)) continue;
                    double distance = end.Point.DistanceTo(candidate.Point);
                    if (distance >= 0.12 * mm)
                    {
                        Vector3d direction = (candidate.Point - end.Point) / distance;
                        if (direction * end.Inward > -ExistingGapDirection ||
                            direction * candidate.Inward < ExistingGapDirection) continue;
                    }
                    if (distance < best)
                    {
                        next = best;
                        best = distance;
                        closest = candidate;
                    }
                    else if (distance < next) next = distance;
                }
                if (closest != null && (next >= maximum - accuracy || next - best > join))
                    end.DraftingSeam = closest;
            }
            foreach (End end in ends)
                if (end.DraftingSeam != null && end.DraftingSeam.DraftingSeam == end)
                    Union(end.Piece.Component, end.DraftingSeam.Piece.Component);
        }

        private bool CanFollow(End a, End b)
        {
            Piece p = a.Piece;
            Piece q = b.Piece;
            if (!p.Cut.Editable || !q.Cut.Editable || a.Inward * b.Inward > -SmoothDirection)
                return false;
            if (p == q) return p.Geometry.IsClosed;
            if (p.Line || q.Line) return p.Line && q.Line;
            return p.Round && q.Round && p.Arc.Center.DistanceTo(q.Arc.Center) <= join
                && Math.Abs(p.Arc.Radius - q.Arc.Radius) <= join;
        }

        private int Find(int i)
        {
            while (i != parent[i])
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        private void Union(int a, int b)
        {
            parent[Find(a)] = Find(b);
        }

        private void PlanRun(End first, HashSet<Piece> visited, List<Node> results)
        {
            Piece initial = first.Piece;
            if (!CanPlanOpenPiece(initial) || visited.Contains(initial)) return;
            var run = new List<End>();
            double length = 0;
            End last = first;
            End current = first;
            while (current != null && CanPlanOpenPiece(current.Piece) && visited.Add(current.Piece))
            {
                run.Add(current);
                length += current.Piece.Length;
                last = current.Other;
                current = last.Smooth;
            }
            bool closed = current == first;
            double minimum = (initial.Line ? MinimumStraight : MinimumBend) * mm;
            if (length + accuracy < minimum) return;
            if (initial.Round && (initial.Arc.Radius < MinimumRadius * mm ||
                (!closed && IsFillet(first, last, length)))) return;

            int number = Math.Max(closed ? 2 : 1, (int)Math.Round(length / (Pitch * mm)));
            double band = length / number;
            for (int i = 0; i < number; i++)
            {
                double desired = (i + 0.5) * band;
                // Shift within the middle half of each band to avoid crossings and seams.
                double shift = Math.Min(band * 0.25, desired - CornerMargin * mm - width / 2);
                shift = Math.Min(shift, length - desired - CornerMargin * mm - width / 2);
                if (shift < 0) continue;
                Node node = FindFreePosition(run, desired, shift);
                if (node != null) results.Add(node);
            }
        }

        private bool CanPlanOpenPiece(Piece piece)
        {
            return IsUnprocessed(piece) && !outlineByPiece.ContainsKey(piece) && !boundaryDividers.Contains(piece);
        }

        private bool IsUnprocessed(Piece piece)
        {
            Outline outline;
            bool processed = outlineByPiece.TryGetValue(piece, out outline)
                ? outline.Completed || outline.Unresolved
                : completed[Find(piece.Component)] || completedBlocks.Contains(piece.Cut.BlockGroup);
            return !processed && CanUseOutlinePiece(piece);
        }

        private bool CanUseOutlinePiece(Piece piece)
        {
            return piece.Cut.Editable && !referencePieces.Contains(piece) &&
                !interiorPieces.Contains(piece) && !featurePieces.Contains(piece);
        }

        private static bool IsFillet(End first, End last, double length)
        {
            return length / first.Piece.Arc.Radius <= 125 * Math.PI / 180
                && TouchesStraight(first) && TouchesStraight(last);
        }

        private static bool TouchesStraight(End end)
        {
            return end.Contacts == 1 && end.Neighbor.Piece.Line &&
                end.Inward * end.Neighbor.Inward < -SmoothDirection;
        }

        private Node FindFreePosition(List<End> run, double desired, double shift)
        {
            Node atCenter = AtDistance(run, desired);
            if (atCenter != null || shift <= accuracy) return atCenter;

            int steps = Math.Max(1, (int)Math.Ceiling(shift / (0.2 * mm)));
            for (int i = 1; i <= steps; i++)
            {
                double delta = shift * i / steps;
                Node node = AtDistance(run, desired - delta) ?? AtDistance(run, desired + delta);
                if (node != null) return node;
            }
            return null;
        }

        private Node AtDistance(IEnumerable<End> run, double position, double gapMm = 0)
        {
            if (gapMm == 0) gapMm = widthMm;
            double half = gapMm * mm / 2;
            foreach (End end in run)
            {
                Piece piece = end.Piece;
                if (position > piece.Length)
                {
                    position -= piece.Length;
                    continue;
                }

                double center = end.AtStart ? position : piece.Length - position;
                if (center < half + accuracy || piece.Length - center < half + accuracy) return null;
                double t0, tm, t1;
                Curve curve = piece.Geometry;
                if (!curve.LengthParameter(center - half, out t0) ||
                    !curve.LengthParameter(center, out tm) ||
                    !curve.LengthParameter(center + half, out t1)) return null;
                if (!piece.Line && !piece.Round &&
                    new[] { t0, tm, t1 }.Any(t => curve.CurvatureAt(t).Length > 1 / (MinimumRadius * mm)))
                    return null;

                Point3d point = curve.PointAt(tm);
                // Every point in the removed interval is at most half a gap away from its center.
                if (Obstructed(curve, point, half)) return null;
                return new Node { Center = point, WidthMm = gapMm, Spans = new[] { new GapSpan {
                    Cut = piece.Cut, Start = piece.Offset + center - half, End = piece.Offset + center + half
                } } };
            }
            return null;
        }

        private bool Obstructed(Curve owner, Point3d center, double halfGap, HashSet<Curve> sameOutline = null)
        {
            return FindBlocker(owner, center, halfGap, sameOutline) != null;
        }

        private Curve FindBlocker(Curve owner, Point3d center, double halfGap, HashSet<Curve> sameOutline)
        {
            Curve blocked = null;
            double radius = ObstacleClearance * mm + halfGap;
            obstacleIndex.Search(new Sphere(center, radius), (s, e) =>
            {
                Curve other = obstacles[e.Id];
                if (other == owner || (sameOutline != null && sameOutline.Contains(other))) return;
                // Engraving can run nearby. Keep it clear of the bridge itself.
                double clearance = engravingLines.Contains(other) || (greenEngraving && greenLines.Contains(other))
                    ? halfGap + join : radius;
                double t;
                if (other.ClosestPoint(center, out t, clearance) &&
                    other.PointAt(t).DistanceTo(center) <= clearance)
                {
                    blocked = other;
                    e.Cancel = true;
                }
            });
            return blocked;
        }

        internal bool NeedsGreenLineReview(PartReview part)
        {
            return !greenEngraving && part.Blocker != null && greenLines.Contains(part.Blocker);
        }

        public void Dispose()
        {
            obstacleIndex.Dispose();
            endpointIndex.Dispose();
            foreach (Outline outline in outlines) outline.Boundary.Dispose();
            foreach (Piece piece in pieces) piece.Geometry.Dispose();
        }
    }
}
