using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        // 1223.3dm, block 20220415.10014231. Five 4 mm spans at a 6 mm pitch.
        // Existing gap centers on the end and central spans are 0.9125 mm in from each end.
        private const double SpanPitch = 1.5;
        private const double EndGapFraction = 0.9125 / 4;
        private const double ProfileHalfHeight = 1.25;

        private void PlanReferenceParts(List<Node> results)
        {
            Piece[] spans = pieces.Where(p => p.Line && p.Length >= MinimumStraight * mm &&
                !interiorPieces.Contains(p)).ToArray();
            if (spans.Length < 5) return;

            using (var index = new RTree())
            {
                for (int i = 0; i < spans.Length; i++) index.Insert(Midpoint(spans[i]), i);
                foreach (Piece first in spans)
                {
                    if (referencePieces.Contains(first)) continue;
                    double length = first.Length;
                    double pitch = length * SpanPitch;
                    double tolerance = Math.Max(join * 2, length * 0.015);
                    Point3d origin = Midpoint(first);
                    var near = new List<Piece>();
                    index.Search(new Sphere(origin, pitch + tolerance), (s, e) => near.Add(spans[e.Id]));
                    var across = first.Finish.Point - first.Start.Point;
                    across.Unitize();
                    foreach (Piece second in near)
                    {
                        Vector3d along = Midpoint(second) - origin;
                        if (Math.Abs(along.Length - pitch) > tolerance ||
                            Math.Abs(along * across) > tolerance ||
                            !MatchingSpan(second, across, length, tolerance)) continue;
                        along -= (along * across) * across;
                        if (!along.Unitize()) continue;

                        var matches = new Piece[5];
                        matches[0] = first;
                        matches[1] = second;
                        for (int i = 2; i < matches.Length; i++)
                        {
                            matches[i] = FindSpan(index, spans, origin + i * pitch * along, across, length, tolerance);
                            if (matches[i] == null) break;
                        }
                        if (matches.Any(p => p == null || referencePieces.Contains(p))) continue;

                        var plane = new Plane(origin, along, across);
                        var profile = pieces.Where(p => InsideProfile(p, plane, length, tolerance)).ToList();
                        if (!MatchesReferenceProfile(matches, profile, plane, length, tolerance)) continue;
                        var connected = ConnectedProfile(matches, profile, tolerance);
                        if (!connected.Any(IsUnprocessed)) continue;

                        ReferenceParts++;
                        for (int i = 0; i < matches.Length; i++)
                        {
                            Piece span = matches[i];
                            if (!IsUnprocessed(span)) continue;
                            if (i % 2 == 1) AddReferenceNode(span, 0.5, results);
                            else
                            {
                                AddReferenceNode(span, EndGapFraction, results);
                                AddReferenceNode(span, 1 - EndGapFraction, results);
                            }
                        }
                        referencePieces.UnionWith(connected);
                        break;
                    }
                }
            }
        }

        private static Point3d Midpoint(Piece piece)
        {
            return piece.Start.Point + (piece.Finish.Point - piece.Start.Point) * 0.5;
        }

        private static bool MatchingSpan(Piece candidate, Vector3d across, double length, double tolerance)
        {
            return Math.Abs(candidate.Length - length) <= tolerance &&
                Math.Abs(candidate.Start.Inward * across) >= SmoothDirection;
        }

        private static Piece FindSpan(RTree index, Piece[] spans, Point3d at, Vector3d across,
            double length, double tolerance)
        {
            Piece best = null;
            double nearest = tolerance;
            index.Search(new Sphere(at, tolerance), (s, e) =>
            {
                Piece piece = spans[e.Id];
                double distance = at.DistanceTo(Midpoint(piece));
                if (distance <= nearest && MatchingSpan(piece, across, length, tolerance))
                {
                    nearest = distance;
                    best = piece;
                }
            });
            return best;
        }

        private static bool InsideProfile(Piece piece, Plane plane, double length, double tolerance)
        {
            BoundingBox box = piece.Geometry.GetBoundingBox(plane);
            return box.IsValid && box.Min.X >= -tolerance && box.Max.X <= 4 * SpanPitch * length + tolerance &&
                box.Min.Y >= -ProfileHalfHeight * length - tolerance &&
                box.Max.Y <= ProfileHalfHeight * length + tolerance &&
                box.Min.Z >= -tolerance && box.Max.Z <= tolerance;
        }

        private static bool MatchesReferenceProfile(Piece[] spans, List<Piece> profile, Plane plane,
            double length, double tolerance)
        {
            Piece[] arcs = profile.Where(p => p.Round).ToArray();
            // Check shoulders at the outside and center so equally spaced rectangular dividers are excluded.
            foreach (int i in new[] { 0, 2, 4 })
                foreach (End end in new[] { spans[i].Start, spans[i].Finish })
                    if (!HasArc(arcs, end.Point, length / 2, tolerance)) return false;

            // Eight small semicircle tips sit above and below the row of spans.
            for (int i = 0; i < 4; i++)
            {
                double x = (i + 0.5) * SpanPitch * length;
                double y = ProfileHalfHeight * length;
                if (!HasArc(arcs, plane.PointAt(x, y), length / 4, tolerance) ||
                    !HasArc(arcs, plane.PointAt(x, -y), length / 4, tolerance)) return false;
            }
            return true;
        }

        private static bool HasArc(IEnumerable<Piece> arcs, Point3d at, double radius, double tolerance)
        {
            return arcs.Any(p => Math.Abs(p.Arc.Radius - radius) <= tolerance &&
                IsOnCurve(p.Geometry, at, tolerance));
        }

        private static HashSet<Piece> ConnectedProfile(Piece[] spans, List<Piece> profile, double tolerance)
        {
            var connected = new HashSet<Piece>(spans);
            var queue = new Queue<Piece>(spans);
            while (queue.Count > 0)
            {
                Piece part = queue.Dequeue();
                foreach (Piece next in profile)
                {
                    if (connected.Contains(next) || !Touches(part, next, tolerance)) continue;
                    connected.Add(next);
                    queue.Enqueue(next);
                }
            }
            return connected;
        }

        private static bool Touches(Piece a, Piece b, double tolerance)
        {
            return IsOnCurve(a.Geometry, b.Start.Point, tolerance) ||
                IsOnCurve(a.Geometry, b.Finish.Point, tolerance) ||
                IsOnCurve(b.Geometry, a.Start.Point, tolerance) ||
                IsOnCurve(b.Geometry, a.Finish.Point, tolerance);
        }

        private static bool IsOnCurve(Curve curve, Point3d point, double tolerance)
        {
            double parameter;
            return curve.ClosestPoint(point, out parameter, tolerance) &&
                curve.PointAt(parameter).DistanceTo(point) <= tolerance;
        }

        private void AddReferenceNode(Piece piece, double fraction, List<Node> results)
        {
            double distance = piece.Length * fraction;
            if (Math.Min(distance, piece.Length - distance) < CornerMargin * mm + width / 2) return;
            Node node = AtDistance(new[] { piece.Start }, distance);
            if (node != null) results.Add(node);
        }
    }
}
