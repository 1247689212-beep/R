using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        private const double ManufacturingStraight = 12;
        private const double ManufacturingRadius = 15;
        private const double ManufacturingClearance = 3;

        private sealed class BridgeSite
        {
            internal Node Node;
            internal double Station;
            internal Vector3d FromCenter;
        }

        private void PlanManufacturingNodes(List<Node> results)
        {
            foreach (Outline outline in outlines)
            {
                if (outline.Interior || outline.Unresolved ||
                    outline.Edges.Any(edge => !CanUseOutlinePiece(edge.Piece)) ||
                    outline.Existing.Length != 0 || outline.Completed ||
                    outline.Edges.Any(edge => edge.Piece.Cut.PreviouslyCut)) continue;

                Circle circle;
                if (TryGetOutlineCircle(outline, out circle))
                {
                    outline.Circle = circle;
                    outline.Target = 4;
                    int before = results.Count;
                    if (circle.Radius >= (ManufacturingRadius * mm) - accuracy)
                        PlanCircularQuadrants(outline, circle, results);
                    if (results.Count == before) outline.ReviewReason = "圆件半径不足或四等分落点受阻";
                    continue;
                }

                FindEdgeNotches(outline, new List<OutlineRun>());
                var runs = ManufacturingRuns(outline);
                CurveOrientation orientation = outline.Boundary.ClosedCurveOrientation(outline.Plane);
                double perimeter = outline.Edges.Sum(edge => edge.Piece.Length);
                var frame = FitPartFrame(outline, outline.Edges.SelectMany(edge => new[] {
                    edge.Point, edge.Piece.Geometry.PointAtNormalizedLength(.5)
                }).ToArray());
                if (frame == null) continue;
                double span = 2 * Math.Max(frame.HalfX, frame.HalfY) / mm;
                outline.Target = span <= 15 ? 1 : perimeter < 90 * mm ? 2 :
                    perimeter < 130 * mm && span < 45 ? 3 : 4;

                var own = new HashSet<Curve>(outline.Edges.Select(edge => edge.Piece.Geometry));
                var forbidden = outline.Edges.Where(edge => featurePieces.Contains(edge.Piece))
                    .Select(edge => edge.Piece.Geometry).ToArray();
                var corners = runs.Select(run => run.Start).ToArray();
                var sites = new List<BridgeSite>();
                var first = new Dictionary<End, double>();
                double station = 0;
                foreach (End edge in outline.Edges)
                {
                    first[edge] = station;
                    station += edge.Piece.Length;
                }

                foreach (var run in runs)
                {
                    double length = run.Edges.Sum(edge => edge.Piece.Length);
                    Piece piece = run.Edges[0].Piece;
                    if (run.Edges.Any(edge => featurePieces.Contains(edge.Piece)) ||
                        (piece.Line ? length < ManufacturingStraight * mm - accuracy :
                         !piece.Round || piece.Arc.Radius < ManufacturingRadius * mm - accuracy ||
                         !IsConvexArc(run.Edges[0], outline.Plane.Normal, orientation))) continue;

                    double margin = ManufacturingClearance * mm + width / 2;
                    if (length < 2 * margin) continue;
                    int divisions = Math.Max(8, Math.Min(48, (int)Math.Ceiling(length / (2 * mm))));
                    for (int i = 0; i <= divisions; i++)
                    {
                        double center = margin + (length - 2 * margin) * i / divisions;
                        var spans = new List<GapSpan>();
                        AddRunSpans(run.Edges, center - width / 2, center + width / 2, spans);
                        if (spans.Count == 0 || Math.Abs(spans.Sum(gap => gap.End - gap.Start) - width) > accuracy)
                            continue;
                        // Evaluate along the oriented run, including reversed split source curves.
                        Point3d point = PointOnRun(run, center);
                        if (!point.IsValid || corners.Any(corner => corner.DistanceTo(point) < margin - accuracy) ||
                            forbidden.Any(curve => WithinClearance(curve, point, margin)) ||
                            Obstructed(null, point, width / 2, own)) continue;
                        sites.Add(new BridgeSite {
                            Node = new Node { Center = point, WidthMm = widthMm, Spans = spans.ToArray() },
                            Station = (first[run.Edges[0]] + center) % perimeter,
                            FromCenter = frame.Coordinates(point)
                        });
                    }
                }

                BridgeSite[] chosen = null;
                for (int count = outline.Target; count > 0 && chosen == null; count--)
                    chosen = ChooseManufacturingSites(sites, count, perimeter);
                if (chosen == null)
                    outline.ReviewReason = "没有满足长度、半径及特征净距的安全落点";
                else
                {
                    if (chosen.Length < outline.Target) outline.ReviewReason = "只有部分节点有安全落点";
                    if (chosen.Length == 4)
                        for (int i = 0; i < 2; i++) chosen[i].Node.Pair = chosen[i + 2].Node.Pair = new object();
                    if (chosen.Length == 2) chosen[0].Node.Pair = chosen[1].Node.Pair = new object();
                    results.AddRange(chosen.Select(site => site.Node));
                }
            }
        }

        private static bool IsConvexArc(End edge, Vector3d normal, CurveOrientation orientation)
        {
            if (orientation == CurveOrientation.Undefined) return false;
            Vector3d left = Vector3d.CrossProduct(normal, edge.Inward);
            double side = left * (edge.Piece.Arc.Center - edge.Point);
            return orientation == CurveOrientation.CounterClockwise ? side > 0 : side < 0;
        }

        private bool WithinClearance(Curve curve, Point3d point, double distance)
        {
            double parameter;
            return curve.ClosestPoint(point, out parameter, distance) &&
                point.DistanceTo(curve.PointAt(parameter)) < distance - accuracy;
        }

        private static Point3d PointOnRun(OutlineRun run, double position)
        {
            foreach (End edge in run.Edges)
            {
                if (position <= edge.Piece.Length)
                    return edge.Piece.Geometry.PointAtLength(edge.AtStart ? position : edge.Piece.Length - position);
                position -= edge.Piece.Length;
            }
            return Point3d.Unset;
        }

        private List<OutlineRun> ManufacturingRuns(Outline outline)
        {
            var runs = new List<OutlineRun>();
            foreach (End edge in outline.Edges)
            {
                if (runs.Count == 0 || !SameManufacturingEdge(runs[runs.Count - 1].Edges.Last(), edge))
                    runs.Add(new OutlineRun());
                runs[runs.Count - 1].Edges.Add(edge);
            }
            if (runs.Count > 1 && SameManufacturingEdge(runs[runs.Count - 1].Edges.Last(), runs[0].Edges[0]))
            {
                runs[runs.Count - 1].Edges.AddRange(runs[0].Edges);
                runs.RemoveAt(0);
            }
            return runs;
        }

        private bool SameManufacturingEdge(End a, End b)
        {
            if (a.Other.Point.DistanceTo(b.Point) > accuracy ||
                a.Other.Inward * b.Inward > -1 + 1e-10 ||
                featurePieces.Contains(a.Piece) != featurePieces.Contains(b.Piece)) return false;
            return (a.Piece.Line && b.Piece.Line) || (a.Piece.Round && b.Piece.Round &&
                a.Piece.Arc.Center.DistanceTo(b.Piece.Arc.Center) <= accuracy &&
                Math.Abs(a.Piece.Arc.Radius - b.Piece.Arc.Radius) <= accuracy);
        }

        private static BridgeSite[] ChooseManufacturingSites(List<BridgeSite> sites, int count, double perimeter)
        {
            BridgeSite[] best = null;
            double bestScore = double.PositiveInfinity;
            double pitch = perimeter / count;
            foreach (BridgeSite anchor in sites)
            {
                var group = new List<BridgeSite> { anchor };
                var balance = anchor.FromCenter;
                double score = 0;
                for (int i = 1; i < count; i++)
                {
                    double target = (anchor.Station + pitch * i) % perimeter;
                    BridgeSite nearest = null;
                    double error = pitch * .19;
                    foreach (var site in sites)
                    {
                        double d = Math.Abs(site.Station - target);
                        d = Math.Min(d, perimeter - d);
                        if (d > error) continue;
                        nearest = site;
                        error = d;
                    }
                    if (nearest == null) break;
                    group.Add(nearest);
                    balance += nearest.FromCenter;
                    score += error / pitch;
                }
                if (group.Count != count) continue;
                if (count > 1) score += balance.Length / count;
                else score += Math.Min(Math.Abs(balance.X), Math.Abs(balance.Y));
                if (score >= bestScore) continue;
                bestScore = score;
                best = group.ToArray();
            }
            return best;
        }
    }
}
