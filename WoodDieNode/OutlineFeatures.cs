using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        private sealed class OutlineRun
        {
            internal readonly List<End> Edges = new List<End>();
            internal bool IsStraight { get { return Edges[0].Piece.Line; } }
            internal Point3d Start { get { return Edges[0].Point; } }
            internal Point3d Finish { get { return Edges[Edges.Count - 1].Other.Point; } }
            internal Vector3d Direction { get { return Edges[0].Inward; } }
        }

        private void PlanOutlineFeatures(List<Node> results)
        {
            foreach (Outline outline in outlines)
            {
                if (outline.Interior || outline.Unresolved || !outline.Edges.Any(e => CanUseOutlinePiece(e.Piece)) ||
                    (outline.Completed && outline.Existing.Length == 0)) continue;
                Circle circle;
                if (TryGetOutlineCircle(outline, out circle))
                {
                    outline.Circle = circle;
                    outline.Target = 4;
                    if (outline.Existing.Length == 0) PlanCircularQuadrants(outline, circle, results);
                    else if (CheckExistingWidths(outline, false) && outline.Existing.Length < 4)
                        CompleteCircle(outline, circle, results);
                    foreach (End end in outline.Edges) featurePieces.Add(end.Piece);
                    continue;
                }
                var caps = new List<OutlineRun>();
                FindEdgeNotches(outline, caps);
                PlanBalancedOutline(outline, caps, results);
            }
        }

        private bool TryGetOutlineCircle(Outline outline, out Circle circle)
        {
            if (outline.Boundary.TryGetCircle(out circle, accuracy)) return true;

            // A circle drawn as adjacent arcs may be stored as a polycurve.
            Arc first = outline.Edges[0].Piece.Arc;
            if (!outline.Edges[0].Piece.Round) return false;
            double length = outline.Edges.Sum(e => e.Piece.Length);
            length += outline.Existing.Sum(end => 2 * first.Radius * Math.Asin(
                Math.Min(1, end.Point.DistanceTo(ExistingMate(end).Point) / (2 * first.Radius))));
            if (Math.Abs(length - 2 * Math.PI * first.Radius) > accuracy ||
                outline.Edges.Any(e => !e.Piece.Round || e.Piece.Arc.Center.DistanceTo(first.Center) > accuracy ||
                    Math.Abs(e.Piece.Arc.Radius - first.Radius) > accuracy)) return false;
            circle = new Circle(first.Plane, first.Radius);
            return true;
        }

        private void PlanCircularQuadrants(Outline outline, Circle circle, List<Node> results)
        {
            List<End> edges = outline.Edges;
            if (edges.Any(e => !IsUnprocessed(e.Piece))) return;
            double length = edges.Sum(e => e.Piece.Length);
            if (length / 4 <= width + 2 * join) return;

            Vector3d normal = circle.Normal;
            // The model axes define the quadrants. The original curve seam only defines where
            // distances start, even when each of the four quadrants is a separate arc.
            Vector3d east = Vector3d.XAxis - (normal * Vector3d.XAxis) * normal;
            if (east.SquareLength < 1e-12) east = Vector3d.YAxis - (normal * Vector3d.YAxis) * normal;
            if (!east.Unitize()) return;
            Vector3d north = Vector3d.CrossProduct(normal, east);
            Vector3d start = edges[0].Point - circle.Center;
            if (!start.Unitize()) return;
            Vector3d tangent = Vector3d.CrossProduct(normal, start);
            if (tangent * edges[0].Inward < 0) tangent = -tangent;

            var ownCurves = new HashSet<Curve>(edges.Select(edge => edge.Piece.Geometry));
            double quarterTurn = Math.PI / 4;
            double step = Math.Min(Math.PI / 180, 0.25 * mm / circle.Radius);
            int steps = (int)Math.Ceiling(quarterTurn / step);
            for (int i = 0; i <= steps; i++)
            {
                for (int side = 0; side < (i == 0 ? 1 : 2); side++)
                {
                    double angle = quarterTurn * i / steps * (side == 0 ? 1 : -1);
                    Vector3d right = Math.Cos(angle) * east + Math.Sin(angle) * north;
                    Vector3d top = Math.Cos(angle) * north - Math.Sin(angle) * east;
                    Node[] proposed = MakeCircleNodes(outline, circle, length, start, tangent, right, top, ownCurves);
                    if (proposed == null) continue;
                    proposed[0].Pair = proposed[2].Pair = new object();
                    proposed[1].Pair = proposed[3].Pair = new object();
                    results.AddRange(proposed);
                    outline.Blocker = null;
                    outline.BlockedPoint = Point3d.Unset;
                    if (i != 0) RotatedCircles++;
                    return;
                }
            }
            BlockedCircles++;
        }

        private Node[] MakeCircleNodes(Outline outline, Circle circle, double length, Vector3d start,
            Vector3d tangent, Vector3d right, Vector3d top, HashSet<Curve> ownCurves)
        {
            var proposed = new List<Node>(4);
            foreach (Vector3d direction in new[] { right, top, -right, -top })
            {
                Point3d center = circle.Center + circle.Radius * direction;
                Curve blocker = FindBlocker(null, center, width / 2, ownCurves);
                if (blocker != null)
                {
                    if (outline.Blocker == null) { outline.Blocker = blocker; outline.BlockedPoint = center; }
                    return null;
                }
                double angle = Math.Atan2(direction * tangent, direction * start);
                if (angle < 0) angle += 2 * Math.PI;
                double from = angle * length / (2 * Math.PI) - width / 2;
                if (from < 0) from += length;
                double to = from + width;
                var spans = new List<GapSpan>();
                AddRunSpans(outline.Edges, from, Math.Min(to, length), spans);
                if (to > length) AddRunSpans(outline.Edges, 0, to - length, spans);
                proposed.Add(new Node { Center = center, WidthMm = widthMm, Spans = spans.ToArray() });
            }
            return proposed.ToArray();
        }

        private Point3d ExistingCenter(End end)
        {
            return end.Point + 0.5 * (ExistingMate(end).Point - end.Point);
        }

        private static Vector3d[] CircleDirections(Circle circle, Point3d anchor)
        {
            Vector3d right = anchor - circle.Center;
            right.Unitize();
            Vector3d top = Vector3d.CrossProduct(circle.Normal, right);
            return new[] { right, top, -right, -top };
        }

        private int CircleSlots(Circle circle, Vector3d[] directions, IEnumerable<Point3d> centers)
        {
            double tolerance = Math.Max(join * 2, 0.04 * mm);
            int occupied = 0;
            foreach (Point3d point in centers)
            {
                Vector3d radial = point - circle.Center;
                if (!radial.Unitize()) return -1;
                int slot = Array.FindIndex(directions, direction => (radial - direction).Length * circle.Radius <= tolerance);
                if (slot < 0 || (occupied & (1 << slot)) != 0) return -1;
                occupied |= 1 << slot;
            }
            return occupied;
        }

        private void CompleteCircle(Outline outline, Circle circle, List<Node> results)
        {
            Point3d[] old = outline.Existing.Select(ExistingCenter).ToArray();
            Vector3d[] directions = CircleDirections(circle, old[0]);
            int occupied = CircleSlots(circle, directions, old);
            if (occupied < 0) return;

            double tolerance = Math.Max(join * 2, 0.04 * mm);
            var allowed = new HashSet<Piece>(outline.Edges.Select(edge => edge.Piece).Where(CanUseOutlinePiece));
            var proposed = new Node[4];
            for (int i = 0; i < directions.Length; i++)
            {
                if ((occupied & (1 << i)) != 0) continue;
                Point3d point = circle.Center + circle.Radius * directions[i];
                foreach (Piece piece in allowed)
                {
                    double parameter;
                    if (!piece.Geometry.ClosestPoint(point, out parameter, tolerance)) continue;
                    double at = piece.Geometry.GetLength(new Interval(piece.Geometry.Domain.T0, parameter));
                    proposed[i] = AtSmoothSeam(piece, at, allowed, widthMm, (CornerMargin + widthMm / 2) * mm);
                    if (proposed[i] != null) break;
                }
                if (proposed[i] == null)
                {
                    var own = new HashSet<Curve>(allowed.Select(piece => piece.Geometry));
                    outline.Blocker = FindBlocker(null, point, width / 2, own);
                    outline.BlockedPoint = point;
                    BlockedCircles++;
                    return;
                }
            }
            for (int i = 0; i < 2; i++)
                if (proposed[i] != null && proposed[i + 2] != null)
                    proposed[i].Pair = proposed[i + 2].Pair = new object();
            results.AddRange(proposed.Where(node => node != null));
        }

        private void AddRunSpans(List<End> edges, double from, double to, List<GapSpan> spans)
        {
            double position = 0;
            foreach (End edge in edges)
            {
                Piece piece = edge.Piece;
                double next = position + piece.Length;
                double left = Math.Max(0, from - position);
                double right = Math.Min(piece.Length, to - position);
                if (right - left > accuracy * 0.01)
                    spans.Add(new GapSpan {
                        Cut = piece.Cut,
                        Start = piece.Offset + (edge.AtStart ? left : piece.Length - right),
                        End = piece.Offset + (edge.AtStart ? right : piece.Length - left)
                    });
                if (next >= to) break;
                position = next;
            }
        }

        private List<OutlineRun> OrderedRuns(Outline outline, bool includeExistingGaps = false)
        {
            var runs = new List<OutlineRun>();
            OutlineRun current = null;
            foreach (End edge in outline.Edges)
            {
                if (current == null || !current.IsStraight || !edge.Piece.Line ||
                    current.Direction * edge.Inward < SmoothDirection ||
                    !ContinuousRun(current, edge, includeExistingGaps))
                {
                    current = new OutlineRun();
                    runs.Add(current);
                }
                current.Edges.Add(edge);
            }
            if (runs.Count > 1)
            {
                OutlineRun last = runs[runs.Count - 1];
                OutlineRun first = runs[0];
                if (last.IsStraight && first.IsStraight && last.Direction * first.Direction >= SmoothDirection &&
                    ContinuousRun(last, first.Edges[0], includeExistingGaps))
                {
                    last.Edges.AddRange(first.Edges);
                    runs.RemoveAt(0);
                }
            }
            return runs;
        }

        private bool ContinuousRun(OutlineRun run, End next, bool includeExistingGaps)
        {
            return run.Finish.DistanceTo(next.Point) <= join ||
                (includeExistingGaps && ExistingMate(run.Edges[run.Edges.Count - 1].Other) == next);
        }

        private void FindEdgeNotches(Outline outline, List<OutlineRun> caps)
        {
            List<OutlineRun> runs = OrderedRuns(outline);
            for (int i = 0; i < runs.Count; i++)
            {
                OutlineRun rail = runs[i];
                if (!rail.IsStraight) continue;
                Vector3d across = Vector3d.CrossProduct(outline.Plane.Normal, rail.Direction);
                if (!across.Unitize()) continue;
                // A squared notch has three runs, and up to four intervening corner fillets.
                for (int count = 3; count <= 7 && count + 2 <= runs.Count; count++)
                {
                    OutlineRun next = runs[(i + count + 1) % runs.Count];
                    if (!ReturnsToRail(rail, next, across)) continue;
                    var detour = new List<OutlineRun>(count);
                    for (int k = 1; k <= count; k++) detour.Add(runs[(i + k) % runs.Count]);
                    if (FindNotch(outline, rail, next, detour, across, caps)) break;
                }
            }
        }

        private bool ReturnsToRail(OutlineRun rail, OutlineRun next, Vector3d across)
        {
            if (!next.IsStraight || next.Direction * rail.Direction < SmoothDirection) return false;
            Vector3d opening = next.Start - rail.Finish;
            double mouth = opening * rail.Direction;
            return Math.Abs(opening * across) <= join && mouth > join;
        }

        private bool FindNotch(Outline outline, OutlineRun rail, OutlineRun exit, List<OutlineRun> detour,
            Vector3d across, List<OutlineRun> caps)
        {
            End[] edges = detour.SelectMany(run => run.Edges).ToArray();
            if (edges.Any(e => e.Point.DistanceTo(e.Other.Point) <= accuracy ||
                featurePieces.Contains(e.Piece) || referencePieces.Contains(e.Piece))) return false;

            Point3d origin = rail.Finish;
            double mouth = (exit.Start - origin) * rail.Direction;
            double low = 0, high = 0, progress = 0;
            foreach (End edge in edges)
            {
                Point3d middle = edge.Piece.Geometry.PointAt(edge.Piece.Geometry.Domain.Mid);
                foreach (Point3d point in new[] { edge.Point, middle, edge.Other.Point })
                {
                    Vector3d relative = point - origin;
                    double x = relative * rail.Direction;
                    // Side legs can step outward by the model tolerance, but must not fold back.
                    if (x < progress - join || x > mouth + join) return false;
                    progress = Math.Max(progress, x);
                    double y = relative * across;
                    low = Math.Min(low, y);
                    high = Math.Max(high, y);
                }
            }
            double depth = Math.Max(-low, high);
            if ((low < -join && high > join) || depth <= join)
                return false;

            // A cap is the straight cross edge at the deepest point, whether the feature faces
            // inward (notch) or outward (tab). A fully rounded tip has no such edge.
            OutlineRun[] parallel = detour.Where(run => run.IsStraight &&
                run.Direction * rail.Direction >= SmoothDirection).ToArray();
            // An intermediate ledge belongs to the outline itself. It is common on long
            // parts with a central bulge and must not be mistaken for the side of one tab.
            if (parallel.Any(run => Math.Abs(Math.Abs((run.Start - origin) * across) - depth) > join ||
                Math.Abs(Math.Abs((run.Finish - origin) * across) - depth) > join))
                return false;
            OutlineRun cap = parallel.OrderByDescending(run => run.Start.DistanceTo(run.Finish)).FirstOrDefault();
            if (cap == null)
            {
                // A shallow exterior sweep, such as the rounded bottom of a plate, is
                // part of the perimeter. Only a substantial rounded cap implies a slot.
                Arc[] arcs = edges.Where(edge => edge.Piece.Round).Select(edge => edge.Piece.Arc).ToArray();
                if (!arcs.Any(arc => arcs.Where(other => other.Center.DistanceTo(arc.Center) <= join &&
                    Math.Abs(other.Radius - arc.Radius) <= join).Sum(other => other.Length / other.Radius) >= 2 * Math.PI / 3))
                    return false;
            }
            if (cap != null && cap.Edges.All(edge => CanUseOutlinePiece(edge.Piece))) caps.Add(cap);

            Point3d mouthCenter = origin + rail.Direction * (mouth / 2);
            if (outline.Boundary.Contains(mouthCenter, outline.Plane, join) == PointContainment.Inside)
                foreach (OutlineRun run in detour.Where(run => run.IsStraight && Math.Abs(run.Direction * rail.Direction) < .04))
                    foreach (End edge in run.Edges.Where(edge => CanUseOutlinePiece(edge.Piece)))
                        outline.ExteriorTabSides.Add(edge.Piece);
            foreach (End edge in edges) featurePieces.Add(edge.Piece);
            return true;
        }

    }
}
