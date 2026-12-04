using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        private enum Balance { Opposite, AcrossX, AcrossY, Diagonal, OtherDiagonal }

        private sealed class PartFrame
        {
            internal Plane Plane;
            internal double HalfX, HalfY;
            internal HashSet<Piece> Eligible;
            internal LayoutSpacing Spacing;
            internal Vector3d Coordinates(Point3d point)
            {
                Vector3d offset = point - Plane.Origin;
                return new Vector3d((offset * Plane.XAxis) / HalfX, (offset * Plane.YAxis) / HalfY, 0);
            }
            internal Point3d PointAt(Vector3d at)
            {
                return Plane.PointAt(at.X * HalfX, at.Y * HalfY);
            }
        }

        private sealed class Site
        {
            internal Piece Piece;
            internal double Distance;
            internal Node Node;
            internal Vector3d At;
            internal bool Existing;
            internal double PerimeterAt, RunAt, RunLength;
            internal OutlineRun Run;
        }

        private sealed class Layout
        {
            internal readonly List<Site[]> Groups = new List<Site[]>();
            internal double Score;
        }

        private sealed class GroupChoice
        {
            internal Site[] Sites;
            internal double Score, MirrorError;
        }

        private static readonly Balance[] Balances = {
            Balance.Opposite, Balance.AcrossX, Balance.AcrossY, Balance.Diagonal, Balance.OtherDiagonal
        };
        private const double SmallPartSpan = 15;
        private const double LargePartSpan = 90;
        private const double LargePartWidth = 40;
        private const double EightNodeSpan = 140;
        private const double EightNodeWidth = 55;
        private const double WideWoodGap = 0.35;

        private void PlanBalancedOutline(Outline outline, List<OutlineRun> caps, List<Node> results)
        {
            Point3d[] samples = outline.Edges.SelectMany(edge => new[] {
                edge.Point, edge.Piece.Geometry.PointAtNormalizedLength(0.25),
                edge.Piece.Geometry.PointAtNormalizedLength(0.5),
                edge.Piece.Geometry.PointAtNormalizedLength(0.75)
            }).ToArray();
            PartFrame frame = FitPartFrame(outline, samples);
            if (frame == null) return;
            double major = 2 * Math.Max(frame.HalfX, frame.HalfY) / mm;
            double minor = 2 * Math.Min(frame.HalfX, frame.HalfY) / mm;
            double sizeTolerance = accuracy / mm;
            bool large = major + sizeTolerance >= LargePartSpan && minor + sizeTolerance >= LargePartWidth;
            bool small = major <= SmallPartSpan + sizeTolerance;
            int target = small ? 3 : !large ? 4 :
                major + sizeTolerance >= EightNodeSpan && minor + sizeTolerance >= EightNodeWidth ? 8 : 6;
            if (target == 8 && outline.Existing.Length >= 6 && outline.Existing.Length < 8) target = 6;
            outline.Target = target;
            outline.Frame = frame;
            outline.LongStrip = IsLongStrip(frame, target);
            Balance[] modes = ApplicableBalances(frame);
            double mirrorTolerance = Math.Max(join * 2, 0.035 * mm);
            Balance[] actualSymmetries = modes.Where(mode => samples.All(point =>
                IsOnCurve(outline.Boundary, frame.PointAt(Reflect(frame.Coordinates(point), mode)), mirrorTolerance))).ToArray();
            outline.Symmetries = actualSymmetries;
            if (!CheckExistingWidths(outline, large && widthMm == 0.30)) return;
            if (outline.Existing.Length >= target) return;

            var capPieces = new HashSet<Piece>(caps.SelectMany(cap => cap.Edges).Select(edge => edge.Piece));
            Piece[] candidates = outline.Edges.Select(edge => edge.Piece)
                .Where(piece => capPieces.Contains(piece) || (CanUseOutlinePiece(piece) && SuitableOutlinePiece(piece))).ToArray();
            if (candidates.Length == 0 && outline.ExteriorTabSides.Count == 0) return;
            frame.Eligible = new HashSet<Piece>(candidates);
            if ((large || outline.LongStrip) && outline.Existing.Length == 0)
                frame.Spacing = new LayoutSpacing(outline, OrderedRuns(outline));

            if (outline.Existing.Length != 0 && actualSymmetries.Length == 0) return;
            var sites = SampleOutlineSites(outline, frame, candidates);
            Site[] anchors = outline.Existing.Select(end =>
            {
                Point3d point = ExistingCenter(end);
                return new Site { Existing = true, Node = new Node { Center = point }, At = frame.Coordinates(point) };
            }).ToArray();

            Layout layout = outline.LongStrip && anchors.Length == 0 ? PlanLongStrip(outline, frame, sites, candidates) : null;
            if (layout == null)
                layout = SearchLayout(frame, sites, candidates, modes, actualSymmetries, target, mirrorTolerance, anchors);
            if (layout == null && small && anchors.Length == 0)
            {
                Piece[] fallback = candidates.Concat(outline.ExteriorTabSides).Distinct().ToArray();
                if (fallback.Length > candidates.Length)
                {
                    frame.Eligible = new HashSet<Piece>(fallback);
                    sites = SampleOutlineSites(outline, frame, fallback);
                }
                layout = SmallPerimeterLayout(outline.Boundary, sites);
            }
            if (layout == null && target == 8)
            {
                layout = SearchLayout(frame, sites, candidates, modes, actualSymmetries, 6, mirrorTolerance, anchors);
                if (layout != null) outline.Target = 6;
            }
            bool usedFallback = false;
#if WOODNEST_SUITE
            if (layout == null && anchors.Length == 0)
            {
                layout = LongestStraightLayout(outline, frame, candidates, target);
                usedFallback = layout != null;
                if (usedFallback) LongestFallbacks++;
            }
#endif
            if (layout == null) return;
            if (!usedFallback && !large && !small && !outline.LongStrip && anchors.Length == 0)
            {
                var spacing = new LayoutSpacing(outline, OrderedRuns(outline));
                Site[] planned = layout.Groups.SelectMany(group => group).ToArray();
                foreach (Site site in planned) spacing.Assign(site);
                if (planned.Where(site => site.Run != null).GroupBy(site => site.Run).Any(run => run.Count() > 1))
                {
                    frame.Spacing = spacing;
                    layout = SearchLayout(frame, SampleOutlineSites(outline, frame, candidates), candidates,
                        modes, actualSymmetries, target, mirrorTolerance, anchors) ?? layout;
                }
            }

            Site[] widePair = null;
            if (large && widthMm == 0.30 && reinforceWood && anchors.Length == 0)
                widePair = layout.Groups.Where(group => group.Length == 2)
                    .OrderByDescending(group => group[0].Node.Center.DistanceTo(group[1].Node.Center))
                    .Select(group => group.Select(site => MakeSite(site.Piece, site.Distance, frame, WideWoodGap)).ToArray())
                    .FirstOrDefault(group => group.All(site => site != null));
            foreach (Site[] group in layout.Groups)
            {
                Site[] chosen = widePair != null &&
                    group[0].Node.Center.DistanceTo(widePair[0].Node.Center) <= accuracy ? widePair : group;
                object pair = chosen.Length == 2 ? new object() : null;
                foreach (Site site in chosen)
                {
                    if (site.Existing) continue;
                    site.Node.Pair = pair;
                    results.Add(site.Node);
                }
            }
        }

        private static Balance[] ApplicableBalances(PartFrame frame)
        {
            return Math.Abs(frame.HalfX - frame.HalfY) <= 0.08 * Math.Max(frame.HalfX, frame.HalfY)
                ? Balances : Balances.Where(mode => !IsDiagonal(mode)).ToArray();
        }

        private bool SuitableOutlinePiece(Piece piece)
        {
            if (!piece.Round) return true;
            return piece.Arc.Radius >= MinimumRadius * mm &&
                !IsFillet(piece.Start, piece.Finish, piece.Length);
        }

        private PartFrame FitPartFrame(Outline outline, Point3d[] points)
        {
            Plane basis = outline.Plane;
            var directions = new List<Vector3d> { basis.XAxis };
            for (int step = 1; step < 45; step++)
            {
                double angle = step * Math.PI / 90;
                directions.Add(Math.Cos(angle) * basis.XAxis + Math.Sin(angle) * basis.YAxis);
            }
            directions.AddRange(outline.Edges.Where(edge => edge.Piece.Line).Select(edge => edge.Inward));
            Arc[] arcs = outline.Edges.Where(edge => edge.Piece.Round).Select(edge => edge.Piece.Arc)
                .OrderByDescending(arc => arc.Length).Take(4).ToArray();
            for (int i = 1; i < arcs.Length; i++)
            {
                Vector3d direction = arcs[i].Center - arcs[0].Center;
                if (direction.Length > join && direction.Unitize()) directions.Add(direction);
            }

            double bestArea = double.MaxValue;
            Plane best = basis;
            foreach (Vector3d axis in directions)
            {
                Vector3d y = Vector3d.CrossProduct(basis.Normal, axis);
                if (!y.Unitize()) continue;
                double lowX = double.MaxValue, highX = double.MinValue;
                double lowY = double.MaxValue, highY = double.MinValue;
                foreach (Point3d point in points)
                {
                    Vector3d offset = point - basis.Origin;
                    double x = offset * axis, cross = offset * y;
                    lowX = Math.Min(lowX, x);
                    highX = Math.Max(highX, x);
                    lowY = Math.Min(lowY, cross);
                    highY = Math.Max(highY, cross);
                }
                double area = (highX - lowX) * (highY - lowY);
                if (area >= bestArea) continue;
                bestArea = area;
                best = new Plane(basis.Origin, axis, y);
            }
            End longestStraight = outline.Edges.Where(edge => edge.Piece.Line)
                .OrderByDescending(edge => edge.Piece.Length).FirstOrDefault();
            Vector3d stableAxis = longestStraight != null ? longestStraight.Inward :
                arcs.Length > 1 ? arcs[1].Center - arcs[0].Center : Vector3d.Zero;
            if (stableAxis.Unitize())
            {
                var stable = new Plane(basis.Origin, stableAxis, Vector3d.CrossProduct(basis.Normal, stableAxis));
                BoundingBox aligned = outline.Boundary.GetBoundingBox(stable);
                BoundingBox rotated = outline.Boundary.GetBoundingBox(best);
                // Long straight edges and major arc centers give a repeatable axis for the
                // symmetric features of a part, even if a sampled box is slightly smaller.
                if ((aligned.Max.X - aligned.Min.X) * (aligned.Max.Y - aligned.Min.Y) <=
                    1.12 * (rotated.Max.X - rotated.Min.X) * (rotated.Max.Y - rotated.Min.Y))
                    best = stable;
            }
            BoundingBox box = outline.Boundary.GetBoundingBox(best);
            if (!box.IsValid || box.Max.X - box.Min.X <= accuracy || box.Max.Y - box.Min.Y <= accuracy) return null;
            best.Origin = best.PointAt(box.Center.X, box.Center.Y);
            return new PartFrame { Plane = best, HalfX = (box.Max.X - box.Min.X) / 2,
                HalfY = (box.Max.Y - box.Min.Y) / 2 };
        }

        private List<Site> SampleOutlineSites(Outline outline, PartFrame frame, Piece[] candidates)
        {
            var sites = new List<Site>();
            double margin = CornerMargin * mm + width / 2;
            double perimeter = outline.Edges.Sum(edge => edge.Piece.Length);
            // Sample all allowed runs, then add exact axis/ray crossings for cardinal targets
            // and points that must stay on a mirror axis.
            Plane[] rays = Enumerable.Range(0, 12).Select(i =>
            {
                double angle = i * Math.PI / 12;
                Vector3d direction = Math.Cos(angle) * frame.HalfX * frame.Plane.XAxis +
                    Math.Sin(angle) * frame.HalfY * frame.Plane.YAxis;
                return new Plane(frame.Plane.Origin, Vector3d.CrossProduct(frame.Plane.Normal, direction));
            }).ToArray();
            foreach (Piece piece in candidates)
            {
                int steps = Math.Min(80, Math.Max(6, (int)Math.Ceiling(180 * piece.Length / perimeter)));
                double from = piece.Start.Smooth == null ? margin : 0;
                double to = piece.Finish.Smooth == null ? piece.Length - margin : piece.Length;
                if (from > to + accuracy) continue;
                for (int i = 0; i <= steps; i++)
                    AddSite(sites, MakeSite(piece, from + (to - from) * i / steps, frame, widthMm));
                for (int i = 0; i < rays.Length; i++)
                {
                    using (var hits = Intersection.CurvePlane(piece.Geometry, rays[i], join))
                    {
                        if (hits == null) continue;
                        foreach (var hit in hits)
                        {
                            if (!hit.IsPoint) continue;
                            double distance = piece.Geometry.GetLength(new Interval(piece.Geometry.Domain.T0, hit.ParameterA));
                            AddSite(sites, MakeSite(piece, distance, frame, widthMm));
                        }
                    }
                }
                AddSite(sites, MakeSite(piece, piece.Length / 2, frame, widthMm));
                if (frame.Spacing != null)
                    foreach (double mark in frame.Spacing.Divisions(piece))
                        AddSite(sites, MakeSite(piece, mark, frame, widthMm));
            }
            return sites;
        }

        private void AddSite(List<Site> sites, Site site)
        {
            if (site != null && !sites.Any(old => old.Node.Center.DistanceTo(site.Node.Center) <= accuracy))
                sites.Add(site);
        }

        private Site MakeSite(Piece piece, double distance, PartFrame frame, double gapMm)
        {
            double margin = (CornerMargin + gapMm / 2) * mm;
            Node node = distance >= margin - accuracy && piece.Length - distance >= margin - accuracy
                ? AtDistance(new[] { piece.Start }, distance, gapMm)
                : AtSmoothSeam(piece, distance, frame.Eligible, gapMm, margin);
            if (node == null) return null;
            var site = new Site { Piece = piece, Distance = distance, Node = node, At = frame.Coordinates(node.Center) };
            if (frame.Spacing != null) frame.Spacing.Assign(site);
            return site;
        }

        private Node AtSmoothSeam(Piece piece, double distance, HashSet<Piece> eligible, double gapMm, double margin)
        {
            var run = new List<End> { piece.Start };
            var connected = new HashSet<Piece> { piece };
            double center = distance, remaining = piece.Length - distance;
            while (center < margin - accuracy)
            {
                End next = run[0].Smooth;
                if (next == null || !eligible.Contains(next.Piece) || !connected.Add(next.Piece)) return null;
                run.Insert(0, next.Other);
                center += next.Piece.Length;
            }
            while (remaining < margin - accuracy)
            {
                End next = run[run.Count - 1].Other.Smooth;
                if (next == null || !eligible.Contains(next.Piece) || !connected.Add(next.Piece)) return null;
                run.Add(next);
                remaining += next.Piece.Length;
            }
            Point3d point = distance <= accuracy ? piece.Start.Point :
                piece.Length - distance <= accuracy ? piece.Finish.Point : piece.Geometry.PointAtLength(distance);
            if (!point.IsValid) return null;
            double half = gapMm * mm / 2;
            var own = new HashSet<Curve>(connected.Select(member => member.Geometry));
            if (Obstructed(null, point, half, own)) return null;
            var spans = new List<GapSpan>();
            AddRunSpans(run, center - half, center + half, spans);
            return new Node { Center = point, WidthMm = gapMm, Spans = spans.ToArray() };
        }

        private Layout SearchLayout(PartFrame frame, List<Site> sites, Piece[] candidates, Balance[] modes,
            Balance[] actualSymmetries, int target, double tolerance, Site[] anchors)
        {
            double start = target == 6 && frame.HalfY > frame.HalfX ? Math.PI / 2 : 0;
            int directions = target == 3 ? 4 : target;
            Vector3d[] rays = Enumerable.Range(0, directions).Select(i =>
            {
                double angle = start + 2 * Math.PI * i / directions;
                return new Vector3d(Math.Cos(angle), Math.Sin(angle), 0);
            }).ToArray();
            Vector3d[][] options = target == 3 ? Enumerable.Range(0, 4)
                .Select(omitted => rays.Where((ray, index) => index != omitted).ToArray()).ToArray() : new[] { rays };

            Layout best = null;
            foreach (Vector3d[] option in options)
                foreach (Balance mode in actualSymmetries.Length == 0 ? modes : actualSymmetries)
                    KeepLayout(ref best, MatchLayout(frame, sites, candidates, option, mode, tolerance, false, anchors));
            if (best != null && frame.Spacing == null) return best;
            if (target != 3 && (actualSymmetries.Length != 0 || frame.Spacing != null))
            {
                double offset = target == 6 ? Math.PI / 2 : Math.PI / target;
                Vector3d[] shifted = rays.Select(ray => new Vector3d(
                    Math.Cos(offset) * ray.X - Math.Sin(offset) * ray.Y,
                    Math.Sin(offset) * ray.X + Math.Cos(offset) * ray.Y, 0)).ToArray();
                foreach (Balance mode in actualSymmetries.Length == 0 ? modes : actualSymmetries)
                    KeepLayout(ref best, MatchLayout(frame, sites, candidates, shifted, mode, tolerance,
                        actualSymmetries.Length == 0, anchors));
            }
            if (actualSymmetries.Length == 0)
                foreach (Vector3d[] option in options)
                    foreach (Balance mode in modes)
                        KeepLayout(ref best, MatchLayout(frame, sites, candidates, option, mode, tolerance, true, anchors));
            if (best == null && target == 3 && anchors.Length == 0)
                foreach (Vector3d[] option in options) KeepLayout(ref best, SmallLayout(sites, option));
            return best;
        }

        private static void KeepLayout(ref Layout best, Layout candidate)
        {
            if (candidate != null && (best == null || candidate.Score < best.Score - 1e-9)) best = candidate;
        }

        private Layout MatchLayout(PartFrame frame, List<Site> sites, Piece[] candidates, Vector3d[] rays,
            Balance mode, double tolerance, bool approximate, Site[] anchors)
        {
            var layout = new Layout();
            var options = frame.Spacing == null ? null : new List<GroupChoice[]>();
            var filled = new bool[rays.Length];
            var fixedSites = new Site[rays.Length];
            foreach (Site anchor in anchors)
            {
                int slot = Enumerable.Range(0, rays.Length).OrderBy(index => DirectionScore(anchor, rays[index])).First();
                if (fixedSites[slot] != null || double.IsInfinity(DirectionScore(anchor, rays[slot]))) return null;
                fixedSites[slot] = anchor;
            }
            for (int i = 0; i < rays.Length; i++)
            {
                if (filled[i]) continue;
                Vector3d reflected = Reflect(rays[i], mode);
                int j = Array.FindIndex(rays, ray => ray * reflected >= 0.999);
                if (j < 0) return null;
                bool single = i == j;
                int firstIndex = i, secondIndex = j;
                if (fixedSites[i] == null && fixedSites[j] != null)
                {
                    firstIndex = j;
                    secondIndex = i;
                }
                Vector3d firstRay = rays[firstIndex], secondRay = rays[secondIndex];
                Site[] best = null;
                double score = double.PositiveInfinity;
                var choices = options == null ? null : new List<GroupChoice>();
                IEnumerable<Site> starts = fixedSites[firstIndex] != null ? new[] { fixedSites[firstIndex] } :
                    sites.Where(site => !double.IsInfinity(DirectionScore(site, firstRay)))
                    .OrderBy(site => DirectionScore(site, firstRay)).Take(36);
                foreach (Site first in starts)
                {
                    if (choices == null && !FarFromLayout(layout, first)) continue;
                    Vector3d expected = Reflect(first.At, mode);
                    if (single)
                    {
                        double error = first.Node.Center.DistanceTo(frame.PointAt(expected));
                        double cost = DirectionScore(first, firstRay) + (expected - first.At).Length * 4;
                        if (approximate ? (expected - first.At).Length <= 0.30 : error <= tolerance)
                        {
                            if (choices != null) choices.Add(new GroupChoice { Sites = new[] { first }, Score = cost,
                                MirrorError = (expected - first.At).Length });
                            if (cost < score && FarFromLayout(layout, first)) { best = new[] { first }; score = cost; }
                        }
                        continue;
                    }

                    IEnumerable<Site> partners = fixedSites[secondIndex] != null ? new[] { fixedSites[secondIndex] } :
                        approximate ? sites : ReflectedSites(candidates, frame, expected, tolerance);
                    if (choices != null && approximate)
                        partners = ReflectedSites(candidates, frame, expected, tolerance).Concat(partners);
                    foreach (Site second in partners)
                    {
                        if (second.Node.Center.DistanceTo(first.Node.Center) < 2 * mm ||
                            (choices == null && !FarFromLayout(layout, second))) continue;
                        double error = (second.At - expected).Length;
                        if (approximate && error > 0.75) continue;
                        if (!approximate && second.Node.Center.DistanceTo(frame.PointAt(expected)) > tolerance) continue;
                        double cost = DirectionScore(first, firstRay) + DirectionScore(second, secondRay) + 2 * error;
                        if (double.IsInfinity(cost)) continue;
                        if (choices != null) choices.Add(new GroupChoice { Sites = new[] { first, second }, Score = cost, MirrorError = error });
                        if (cost >= score || !FarFromLayout(layout, first) || !FarFromLayout(layout, second)) continue;
                        best = new[] { first, second };
                        score = cost;
                    }
                }
                if (best == null) return null;
                filled[i] = filled[j] = true;
                layout.Groups.Add(best);
                layout.Score += score;
                if (choices != null) options.Add(frame.Spacing.Shortlist(choices, best));
            }
            if (options != null) ImproveSpacing(layout, options, frame.Spacing);
            return layout;
        }

        private void ImproveSpacing(Layout layout, List<GroupChoice[]> options, LayoutSpacing spacing)
        {
            GroupChoice[] chosen = options.Select(group => group[0]).ToArray();
            layout.Score = spacing.Score(chosen);
            for (int pass = 0; pass < 3; pass++)
            {
                bool changed = false;
                for (int i = 0; i < options.Count; i++)
                {
                    GroupChoice previous = chosen[i], best = previous;
                    foreach (GroupChoice alternative in options[i])
                    {
                        if (alternative == previous) continue;
                        if (alternative.Sites.Any(site => chosen.Where((choice, j) => j != i)
                            .Any(choice => choice.Sites.Any(other => other.Node.Center.DistanceTo(site.Node.Center) < 2 * mm)))) continue;
                        chosen[i] = alternative;
                        double score = spacing.Score(chosen);
                        if (score >= layout.Score - 1e-9) continue;
                        layout.Score = score;
                        best = alternative;
                    }
                    changed |= previous != best;
                    chosen[i] = best;
                    layout.Groups[i] = best.Sites;
                }
                if (!changed) break;
            }
        }

        private IEnumerable<Site> ReflectedSites(Piece[] candidates, PartFrame frame, Vector3d expected, double tolerance)
        {
            Point3d point = frame.PointAt(expected);
            foreach (Piece piece in candidates)
            {
                double parameter;
                if (!piece.Geometry.ClosestPoint(point, out parameter, tolerance)) continue;
                double length = piece.Geometry.GetLength(new Interval(piece.Geometry.Domain.T0, parameter));
                Site site = MakeSite(piece, length, frame, widthMm);
                if (site != null && site.Node.Center.DistanceTo(point) <= tolerance) yield return site;
            }
        }

        private Layout SmallLayout(List<Site> sites, Vector3d[] rays)
        {
            var layout = new Layout();
            foreach (Vector3d ray in rays)
            {
                Site chosen = sites.Where(site => FarFromLayout(layout, site))
                    .OrderBy(site => DirectionScore(site, ray)).FirstOrDefault();
                if (chosen == null || double.IsInfinity(DirectionScore(chosen, ray))) return null;
                layout.Groups.Add(new[] { chosen });
                layout.Score += DirectionScore(chosen, ray);
            }
            return layout;
        }

        private Layout SmallPerimeterLayout(Curve outline, List<Site> sites)
        {
            double length = outline.GetLength();
            var ordered = new List<Site>();
            foreach (Site site in sites)
            {
                double parameter;
                if (!outline.ClosestPoint(site.Node.Center, out parameter)) continue;
                site.PerimeterAt = parameter <= outline.Domain.T0 ? 0 :
                    outline.GetLength(new Interval(outline.Domain.T0, parameter));
                ordered.Add(site);
            }
            ordered.Sort((a, b) => a.PerimeterAt.CompareTo(b.PerimeterAt));
            Site[] best = null;
            double bestScore = double.PositiveInfinity;
            double minimum = length / 5, ideal = length / 3;
            for (int i = 0; i < ordered.Count - 2; i++)
                for (int j = i + 1; j < ordered.Count - 1; j++)
                {
                    Site a = ordered[i], b = ordered[j];
                    double first = b.PerimeterAt - a.PerimeterAt;
                    if (first < minimum || a.Node.Center.DistanceTo(b.Node.Center) < 2 * mm) continue;
                    for (int k = j + 1; k < ordered.Count; k++)
                    {
                        Site c = ordered[k];
                        double second = c.PerimeterAt - b.PerimeterAt, third = length - first - second;
                        if (third < minimum) break;
                        if (second < minimum || c.Node.Center.DistanceTo(b.Node.Center) < 2 * mm ||
                            c.Node.Center.DistanceTo(a.Node.Center) < 2 * mm) continue;
                        // The three supports must surround the center of the part.
                        double ab = Vector3d.CrossProduct(a.At, b.At).Z;
                        double bc = Vector3d.CrossProduct(b.At, c.At).Z;
                        double ca = Vector3d.CrossProduct(c.At, a.At).Z;
                        if (!(ab > 0 && bc > 0 && ca > 0) && !(ab < 0 && bc < 0 && ca < 0)) continue;
                        double score = Math.Abs(first - ideal) + Math.Abs(second - ideal) + Math.Abs(third - ideal);
                        if (score >= bestScore) continue;
                        best = new[] { a, b, c };
                        bestScore = score;
                    }
                }
            if (best == null) return null;
            var layout = new Layout { Score = bestScore };
            foreach (Site site in best) layout.Groups.Add(new[] { site });
            return layout;
        }

#if WOODNEST_SUITE
        private Layout LongestStraightLayout(Outline outline, PartFrame frame, Piece[] candidates, int target)
        {
            frame.Eligible = new HashSet<Piece>(candidates
                .Concat(outline.ExteriorTabSides.Where(piece => piece.Line && piece.Cut.Editable)));
            List<OutlineRun> ordered = OrderedRuns(outline);
            frame.Spacing = new LayoutSpacing(outline, ordered);
            var runs = ordered.Where(run => run.IsStraight &&
                run.Edges.All(end => frame.Eligible.Contains(end.Piece)))
                .OrderByDescending(run => run.Start.DistanceTo(run.Finish));
            var choices = new List<List<Site>>();
            foreach (OutlineRun run in runs)
            {
                var positions = new List<Site>();
                foreach (End edge in run.Edges)
                {
                    int divisions = Math.Min(24, Math.Max(target, (int)Math.Ceiling(edge.Piece.Length / mm)));
                    for (int i = 1; i < divisions; i++)
                        AddSite(positions, MakeSite(edge.Piece, edge.Piece.Length * i / divisions, frame, widthMm));
                    AddSite(positions, MakeSite(edge.Piece, edge.Piece.Length / 2, frame, widthMm));
                }
                if (positions.Count > 0)
                {
                    Point3d middle = run.Start + (run.Finish - run.Start) * 0.5;
                    choices.Add(positions.OrderBy(site => site.Node.Center.DistanceTo(middle)).ToList());
                }
            }
            var layout = new Layout();
            for (int pass = 0; pass < target && layout.Groups.Count < target; pass++)
                foreach (List<Site> run in choices)
                {
                    Site site = run.FirstOrDefault(candidate => FarFromLayout(layout, candidate));
                    if (site == null) continue;
                    layout.Groups.Add(new[] { site });
                    if (layout.Groups.Count == target)
                    {
                        if (HasUnevenNodes(outline, layout.Groups.Select(g => g[0].Node).ToArray(), target, true))
                            SpreadFallback(outline, frame, candidates, choices, layout);
                        return layout;
                    }
                }
            return null;
        }

        private void SpreadFallback(Outline outline, PartFrame frame, Piece[] candidates,
            List<List<Site>> runs, Layout layout)
        {
            var all = runs.SelectMany(run => run).Concat(SampleOutlineSites(outline, frame,
                candidates.Where(piece => !piece.Line).ToArray())).ToArray();
            double longest = runs[0][0].RunLength;
            double step = outline.Edges.Sum(end => end.Piece.Length) / 80;
            var alternatives = all.GroupBy(site => (int)(site.PerimeterAt / step))
                .Select(bin => bin.OrderByDescending(site => site.RunLength).First())
                .Select(site => new GroupChoice { Sites = new[] { site },
                    Score = site.RunLength > 0 ? 2 * (1 - site.RunLength / longest) : 3 }).ToArray();
            var options = new List<GroupChoice[]>();
            foreach (Site[] group in layout.Groups)
            {
                var initial = new GroupChoice { Sites = group };
                options.Add(options.Count == 0 ? new[] { initial } : new[] { initial }.Concat(alternatives).ToArray());
            }
            ImproveSpacing(layout, options, frame.Spacing);
        }
#endif

        private bool FarFromLayout(Layout layout, Site candidate)
        {
            return layout.Groups.All(group => group.All(site => site.Node.Center.DistanceTo(candidate.Node.Center) >= 2 * mm));
        }

        private static double DirectionScore(Site candidate, Vector3d ray)
        {
            double radius = candidate.At.Length;
            if (radius == 0) return double.PositiveInfinity;
            double reach = candidate.At * ray;
            double alignment = reach / radius;
            return alignment < 0.77 ? double.PositiveInfinity :
                4 * (1 - alignment) + 0.7 * (1 - Math.Min(1, reach));
        }

        private static bool IsDiagonal(Balance mode)
        {
            return mode == Balance.Diagonal || mode == Balance.OtherDiagonal;
        }

        private static Vector3d Reflect(Vector3d at, Balance mode)
        {
            switch (mode)
            {
                case Balance.AcrossX: return new Vector3d(at.X, -at.Y, 0);
                case Balance.AcrossY: return new Vector3d(-at.X, at.Y, 0);
                case Balance.Diagonal: return new Vector3d(at.Y, at.X, 0);
                case Balance.OtherDiagonal: return new Vector3d(-at.Y, -at.X, 0);
                default: return -at;
            }
        }
    }
}
