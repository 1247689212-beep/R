using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodDieNode
{
    internal sealed class PartReview
    {
        internal Curve[] Boundaries;
        internal Curve Blocker;
        internal Point3d BlockedPoint = Point3d.Unset;
        internal int Count, Target;
        internal bool ThinSeams, Uneven;
        internal double[] ConflictingWidths;
        internal string Reason;
    }

    internal sealed partial class Placement
    {
        private sealed class Outline
        {
            internal Curve Boundary;
            internal Plane Plane;
            internal BoundingBox Bounds;
            internal List<End> Edges;
            internal bool Interior, Completed, Unresolved, LongStrip;
            internal End[] Existing;
            internal int Target;
            internal Curve Blocker;
            internal Point3d BlockedPoint = Point3d.Unset;
            internal bool ThinSeams;
            internal double[] ConflictingWidths;
            internal string PartKey;
            internal Circle Circle;
            internal PartFrame Frame;
            internal Balance[] Symmetries;
            internal string ReviewReason;
            internal readonly HashSet<Piece> ExteriorTabSides = new HashSet<Piece>();
        }

        private readonly List<Outline> outlines = new List<Outline>();
        private readonly Dictionary<Piece, Outline> outlineByPiece = new Dictionary<Piece, Outline>();
        private readonly HashSet<Piece> interiorPieces = new HashSet<Piece>();
        private readonly HashSet<Piece> boundaryDividers = new HashSet<Piece>();
        private readonly HashSet<Piece> featurePieces = new HashSet<Piece>();

        private void FindOutlines()
        {
            foreach (var group in pieces.Where(p => p.Cut.Geometry.IsClosed).GroupBy(p => p.Cut))
                AddOutline(group.Key.Geometry.DuplicateCurve(), group.OrderBy(p => p.Offset).Select(p => p.Start).ToList());

            var candidates = new HashSet<Piece>(pieces.Where(piece => !outlineByPiece.ContainsKey(piece)));
            var branches = new Queue<Piece>(candidates.Where(piece => HasLooseEnd(piece, candidates)));
            while (branches.Count > 0)
            {
                Piece branch = branches.Dequeue();
                if (!candidates.Remove(branch)) continue;
                foreach (End end in new[] { branch.Start, branch.Finish })
                    foreach (End neighbor in TopologyNeighbors(end))
                        if (candidates.Contains(neighbor.Piece) && HasLooseEnd(neighbor.Piece, candidates))
                            branches.Enqueue(neighbor.Piece);
            }

            foreach (Piece piece in pieces)
            {
                if (!candidates.Contains(piece) || outlineByPiece.ContainsKey(piece)) continue;
                var edges = new List<End>();
                var visited = new HashSet<Piece>();
                End first = piece.Start;
                End next = first;
                while (next != null && visited.Add(next.Piece))
                {
                    edges.Add(next);
                    next = ContourConnection(next.Other, candidates);
                }
                if (next == first && AddOutline(JoinOutline(edges), edges))
                {
                    if (edges.Any(edge => edge.Other.DraftingSeam != null ||
                        edge.Contacts > 1 || edge.Other.Contacts > 1)) RecoveredOutlines++;
                    foreach (End edge in edges) candidates.Remove(edge.Piece);
                }
            }

            FindUnresolvedOutlines();
            using (var index = new RTree())
            {
                for (int i = 0; i < outlines.Count; i++) index.Insert(outlines[i].Bounds, i);
                foreach (Outline outline in outlines)
                {
                    outline.Interior = PotentialContainers(index, outline.Bounds).Any(outer =>
                        outer != outline && SamePart(outline.PartKey, outer.PartKey) && Coplanar(outline, outer) &&
                        Curve.PlanarClosedCurveRelationship(outline.Boundary, outer.Boundary, outer.Plane, join)
                            == RegionContainment.AInsideB);
                    if (outline.Interior)
                        foreach (End edge in outline.Edges) interiorPieces.Add(edge.Piece);
                }
                foreach (Piece piece in pieces)
                {
                    if (outlineByPiece.ContainsKey(piece)) continue;
                    Outline outer = PotentialContainers(index, piece.Geometry.GetBoundingBox(true))
                        .FirstOrDefault(candidate => SamePart(piece.Cut.PartKey, candidate.PartKey) &&
                            IsInteriorCurve(piece.Geometry, candidate));
                    if (outer == null) continue;
                    if (IsOnCurve(outer.Boundary, piece.Start.Point, join) ||
                        IsOnCurve(outer.Boundary, piece.Finish.Point, join)) boundaryDividers.Add(piece);
                    else interiorPieces.Add(piece);
                }
            }
        }

        private static bool SamePart(string first, string second)
        {
            return first == null || second == null || first == second;
        }

        private void FindUnresolvedOutlines()
        {
            var candidates = new HashSet<Piece>(pieces.Where(piece => !outlineByPiece.ContainsKey(piece)));
            var examined = new HashSet<Piece>();
            foreach (End start in ends)
            {
                if (!candidates.Contains(start.Piece) || examined.Contains(start.Piece) ||
                    TopologyNeighbors(start).Any(c => candidates.Contains(c.Piece))) continue;
                var path = new List<End>();
                End end = start;
                while (end != null && examined.Add(end.Piece))
                {
                    path.Add(end);
                    end = ContourConnection(end.Other, candidates);
                }
                End finish = path[path.Count - 1].Other;
                if (end != null || TopologyNeighbors(finish).Any(c => candidates.Contains(c.Piece))) continue;
                Vector3d across = start.Point - finish.Point;
                double gap = across.Length;
                if (gap <= 0.49 * mm || gap > Math.Min(3 * mm, 0.02 * path.Sum(e => e.Piece.Length)) ||
                    !across.Unitize() || across * start.Inward < ExistingGapDirection ||
                    across * finish.Inward > -ExistingGapDirection) continue;
                Curve boundary = JoinOutline(path);
                if (boundary == null) continue;
                using (var intersections = Intersection.CurveSelf(boundary, join))
                    if (intersections == null || intersections.Count > 0)
                    {
                        boundary.Dispose();
                        continue;
                    }
                if (AddOutline(boundary, path, true) && path.Any(edge => edge.Piece.Cut.Selected)) UnresolvedContours++;
            }
        }

        private static bool HasLooseEnd(Piece piece, HashSet<Piece> candidates)
        {
            return !TopologyNeighbors(piece.Start).Any(end => candidates.Contains(end.Piece)) ||
                !TopologyNeighbors(piece.Finish).Any(end => candidates.Contains(end.Piece));
        }

        private static IEnumerable<End> TopologyNeighbors(End end)
        {
            // Existing nodes and small drafting seams close outlines for analysis only.
            if (end.Contacts != 0) return end.Touching;
            if (end.Gap != null && end.Gap.Gap == end) return new[] { end.Gap };
            if (end.DraftingSeam != null && end.DraftingSeam.DraftingSeam == end)
                return new[] { end.DraftingSeam };
            return Enumerable.Empty<End>();
        }

        private static End ContourConnection(End end, HashSet<Piece> candidates)
        {
            End neighbor = PreferredContinuation(end, candidates);
            return neighbor != null && PreferredContinuation(neighbor, candidates) == end ? neighbor : null;
        }

        private static End PreferredContinuation(End end, HashSet<Piece> candidates)
        {
            End[] options = TopologyNeighbors(end).Where(next => candidates.Contains(next.Piece)).ToArray();
            if (options.Length == 1) return options[0];
            End[] straight = options.Where(next => next.Inward * end.Inward < -SmoothDirection).ToArray();
            return straight.Length == 1 ? straight[0] : null;
        }

        private Curve JoinOutline(List<End> edges)
        {
            var segments = new List<Curve>();
            try
            {
                for (int i = 0; i < edges.Count; i++)
                {
                    End edge = edges[i];
                    Curve curve = edge.Piece.Geometry.DuplicateCurve();
                    segments.Add(curve);
                    if (!edge.AtStart && !curve.Reverse()) return null;
                    Point3d next = edges[(i + 1) % edges.Count].Point;
                    if (edge.Other.Point.DistanceTo(next) > join)
                        segments.Add(new LineCurve(edge.Other.Point, next));
                }
                Curve[] joined = Curve.JoinCurves(segments, join, true);
                if (joined.Length == 1 && joined[0].IsClosed) return joined[0];
                foreach (Curve curve in joined) curve.Dispose();
                return null;
            }
            finally
            {
                foreach (Curve curve in segments) curve.Dispose();
            }
        }

        private bool AddOutline(Curve boundary, List<End> edges, bool unresolved = false)
        {
            if (boundary == null) return false;
            Plane plane;
            if (!boundary.IsValid || !boundary.TryGetPlane(out plane, join))
            {
                boundary.Dispose();
                return false;
            }
            var members = new HashSet<Piece>(edges.Select(edge => edge.Piece));
            End[] existing = edges.Select(edge => edge.Other)
                .Where(end => ExistingMate(end) != null && members.Contains(ExistingMate(end).Piece)).ToArray();
            bool processed = existing.Length != 0 || edges.Any(edge => edge.Piece.Cut.PreviouslyCut);
            var outline = new Outline { Boundary = boundary, Plane = plane,
                Bounds = boundary.GetBoundingBox(true), Edges = edges, Completed = processed, Existing = existing, Unresolved = unresolved,
                ThinSeams = existing.Any(end => end.Gap == null || end.Gap.Gap != end) };
            var keys = edges.Select(edge => edge.Piece.Cut.PartKey).Distinct().ToArray();
            if (keys.Length == 1) outline.PartKey = keys[0];
            outlines.Add(outline);
            foreach (End edge in edges) outlineByPiece.Add(edge.Piece, outline);
            return true;
        }

        private End ExistingMate(End end)
        {
            if (end.Gap != null && end.Gap.Gap == end) return end.Gap;
            End seam = end.DraftingSeam;
            // A noticeable slit already interrupts the laser path. Include it in the
            // support count and flag it for review since it is narrower than a standard tab.
            return seam != null && seam.DraftingSeam == end && end.Point.DistanceTo(seam.Point) >= 0.12 * mm
                ? seam : null;
        }

        private IEnumerable<Outline> PotentialContainers(RTree index, BoundingBox bounds)
        {
            if (!bounds.IsValid) return Enumerable.Empty<Outline>();
            var candidates = new List<Outline>();
            index.Search(bounds, (s, e) =>
            {
                Outline outer = outlines[e.Id];
                BoundingBox box = outer.Bounds;
                box.Inflate(join);
                if (box.Contains(bounds.Min) && box.Contains(bounds.Max)) candidates.Add(outer);
            });
            return candidates;
        }

        private bool Coplanar(Outline a, Outline b)
        {
            return Math.Abs(a.Plane.Normal * b.Plane.Normal) > 0.999999 &&
                Math.Abs(b.Plane.DistanceTo(a.Boundary.PointAtStart)) <= join;
        }

        private bool IsInteriorCurve(Curve curve, Outline outer)
        {
            for (int i = 0; i < 3; i++)
            {
                Point3d at = curve.PointAt(curve.Domain.ParameterAt(i * 0.5));
                PointContainment containment = outer.Boundary.Contains(at, outer.Plane, join);
                if (Math.Abs(outer.Plane.DistanceTo(at)) > join ||
                    (containment != PointContainment.Inside && (i == 1 || containment != PointContainment.Coincident)))
                    return false;
            }
            using (var intersections = Intersection.CurveCurve(curve, outer.Boundary, join, join))
                return intersections != null && intersections.All(hit => hit.IsPoint &&
                    (hit.PointA.DistanceTo(curve.PointAtStart) <= join * 2 ||
                     hit.PointA.DistanceTo(curve.PointAtEnd) <= join * 2));
        }

        internal List<Curve[]> UncutParts(IEnumerable<Node> nodes)
        {
            return ReviewParts(nodes).Select(part => part.Boundaries).ToList();
        }

        internal List<PartReview> ReviewParts(IEnumerable<Node> nodes)
        {
            Node[] included = nodes.Where(n => n.Included).ToArray();
            var changed = new HashSet<CutCurve>(included.SelectMany(n => n.Spans).Select(span => span.Cut));
            var byCut = included.SelectMany(node => node.Spans.Select(span => new { span.Cut, Node = node }))
                .ToLookup(entry => entry.Cut, entry => entry.Node);
            var parts = new List<PartReview>();
            foreach (Outline outline in outlines.Where(o => !o.Interior))
            {
                var contour = outline.Edges.Select(edge => edge.Piece).ToArray();
                if (!contour.Any(p => p.Cut.Selected)) continue;
                Node[] proposed = contour.SelectMany(p => byCut[p.Cut]).Distinct().ToArray();
                int resulting = outline.Existing.Length + proposed.Length;
                bool known = outline.Target > 0 && (!outline.Completed || outline.Existing.Length > 0);
                bool uneven = known && HasUnevenNodes(outline, proposed, resulting);
                if (outline.ReviewReason != null || outline.Unresolved || outline.ThinSeams || outline.ConflictingWidths != null || uneven ||
                    (known ? resulting != outline.Target : !outline.Completed && resulting == 0))
                    parts.Add(new PartReview { Boundaries = new[] { outline.Boundary },
                        Target = outline.Target, Count = resulting, Blocker = outline.Blocker,
                        BlockedPoint = outline.BlockedPoint, ThinSeams = outline.ThinSeams,
                        Uneven = uneven, ConflictingWidths = outline.ConflictingWidths, Reason = outline.ReviewReason });
            }
            var outlineComponents = new HashSet<int>(outlineByPiece.Keys.Select(p => Find(p.Component)));
            foreach (var contour in pieces.Where(p => !outlineByPiece.ContainsKey(p) &&
                !interiorPieces.Contains(p) && !boundaryDividers.Contains(p) &&
                !outlineComponents.Contains(Find(p.Component))).GroupBy(p => Find(p.Component)))
            {
                if (Uncut(contour, changed))
                    parts.Add(new PartReview { Boundaries = contour.Select(p => p.Geometry).ToArray() });
            }
            return parts;
        }

        private bool HasUnevenNodes(Outline outline, Node[] proposed, int resulting, bool checkProposed = false)
        {
            if (resulting < 2 || (!checkProposed && outline.Existing.Length == 0)) return false;
            Point3d[] points = outline.Existing.Select(ExistingCenter).Concat(proposed.Select(node => node.Center)).ToArray();
            if (outline.Circle.IsValid)
            {
                Vector3d[] directions = CircleDirections(outline.Circle, points[0]);
                return CircleSlots(outline.Circle, directions, points) < 0;
            }

            if (resulting < outline.Target || outline.Frame == null) return false;
            if (outline.LongStrip && HasPairedMidpoint(outline.Frame, points)) return true;
            if (outline.Target > 3 && HasCrowdedStraightRun(outline, points)) return true;
            if (outline.Target > 3 && outline.Symmetries.Length > 0)
            {
                PartFrame frame = outline.Frame;
                double tolerance = Math.Max(join * 2, 0.035 * mm);
                if (!outline.Symmetries.Any(mode => points.All(point =>
                    HasPointNear(points, frame.PointAt(Reflect(frame.Coordinates(point), mode)), tolerance))))
                    return true;
            }

            Curve boundary = outline.Boundary;
            double length = boundary.GetLength();
            var distances = new List<double>();
            foreach (Point3d point in points)
            {
                double t;
                if (!boundary.ClosestPoint(point, out t)) return false;
                distances.Add(t <= boundary.Domain.T0 ? 0 : boundary.GetLength(new Interval(boundary.Domain.T0, t)));
            }
            distances.Sort();
            double maximum = 2 * length / outline.Target + join;
            double previous = distances[distances.Count - 1] - length;
            foreach (double distance in distances)
            {
                if (distance - previous > maximum) return true;
                previous = distance;
            }
            return false;
        }

        private bool HasCrowdedStraightRun(Outline outline, Point3d[] points)
        {
            foreach (OutlineRun run in OrderedRuns(outline, true).Where(run => run.IsStraight))
            {
                var line = new Line(run.Start, run.Finish);
                double[] positions = points.Where(point => line.DistanceTo(point, true) <= join)
                    .Select(point => line.ClosestParameter(point)).OrderBy(at => at).ToArray();
                if (positions.Length <= 1) continue;
                for (int i = 0; i < positions.Length; i++)
                    if (Math.Abs(positions[i] - (i + 1.0) / (positions.Length + 1)) > 0.18) return true;
            }
            return false;
        }

        private static bool HasPointNear(IEnumerable<Point3d> points, Point3d expected, double tolerance)
        {
            return points.Any(point => point.DistanceTo(expected) <= tolerance);
        }

        private bool CheckExistingWidths(Outline outline, bool allowWideWood)
        {
            const double toleranceMm = 0.02;
            var widths = new List<double>();
            var reinforced = new List<End>();
            bool mismatch = false;
            foreach (End end in outline.Existing)
            {
                if (end.Gap == null || end.Gap.Gap != end) continue;
                double length = end.Point.DistanceTo(end.Gap.Point);
                if (outline.Circle.IsValid)
                    length = 2 * outline.Circle.Radius * Math.Asin(Math.Min(1, length / (2 * outline.Circle.Radius)));
                double measured = length / mm;
                widths.Add(measured);
                if (Math.Abs(measured - widthMm) <= toleranceMm + accuracy / mm) continue;
                if (allowWideWood && Math.Abs(measured - WideWoodGap) <= toleranceMm + accuracy / mm)
                    reinforced.Add(end);
                else mismatch = true;
            }
            if (!mismatch && (reinforced.Count == 0 ||
                (reinforced.Count == 2 && IsReinforcedPair(outline, reinforced[0], reinforced[1])))) return true;
            outline.ConflictingWidths = widths.Select(w => Math.Round(w, 2)).Distinct().OrderBy(w => w).ToArray();
            return false;
        }

        private bool IsReinforcedPair(Outline outline, End first, End second)
        {
            PartFrame frame = outline.Frame;
            Vector3d a = frame.Coordinates(ExistingCenter(first));
            Point3d b = ExistingCenter(second);
            if (outline.Symmetries.Length > 0)
                return outline.Symmetries.Any(mode => b.DistanceTo(frame.PointAt(Reflect(a, mode))) <=
                    Math.Max(join * 2, 0.035 * mm));
            Vector3d localB = frame.Coordinates(b);
            return ApplicableBalances(frame).Any(mode => (localB - Reflect(a, mode)).Length <= 0.75);
        }

        private bool Uncut(IEnumerable<Piece> contour, HashSet<CutCurve> changed)
        {
            return contour.Any(p => p.Cut.Selected) &&
                !contour.Any(p => completed[Find(p.Component)] || changed.Contains(p.Cut));
        }
    }
}
