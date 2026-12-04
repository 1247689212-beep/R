using System;
using System.Collections.Generic;
using System.Linq;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodDieNode
{
    internal sealed partial class Placement
    {
        private bool IsLongStrip(PartFrame frame, int target)
        {
            double major = Math.Max(frame.HalfX, frame.HalfY);
            double minor = Math.Min(frame.HalfX, frame.HalfY);
            return target == 4 && 2 * major + accuracy >= 90 * mm && major + accuracy >= 5 * minor;
        }

        private static double Along(PartFrame frame, Vector3d at)
        {
            return frame.HalfX >= frame.HalfY ? at.X : at.Y;
        }

        private static double Across(PartFrame frame, Vector3d at)
        {
            return frame.HalfX >= frame.HalfY ? at.Y : at.X;
        }

        private bool HasPairedMidpoint(PartFrame frame, IEnumerable<Point3d> points)
        {
            double[] along = points.Select(point => Along(frame, frame.Coordinates(point))).OrderBy(value => value).ToArray();
            return along.Length == 4 && along[0] < -0.75 && along[3] > 0.75 &&
                Math.Abs(along[1]) <= 0.15 && Math.Abs(along[2]) <= 0.15;
        }

        private Layout PlanLongStrip(Outline outline, PartFrame frame, List<Site> sites, Piece[] candidates)
        {
            double halfLength = Math.Max(frame.HalfX, frame.HalfY);
            Vector3d axis = frame.HalfX >= frame.HalfY ? frame.Plane.XAxis : frame.Plane.YAxis;
            var straight = sites.Where(site => site.Run != null).ToArray();
            var railPieces = new HashSet<Piece>(straight.Where(site => site.RunLength >= 0.20 * halfLength &&
                Math.Abs(site.Run.Direction * axis) >= SmoothDirection).SelectMany(site => site.Run.Edges)
                .Select(edge => edge.Piece));
            Piece[] rails = candidates.Where(railPieces.Contains).ToArray();
            int steps = (int)Math.Max(1, Math.Min(100, Math.Ceiling(0.20 * halfLength / (0.5 * mm))));
            Site[] first = null, second = null;
            for (int i = 0; i <= steps; i++)
            {
                double offset = 0.20 * i / steps;
                Site[] leftOuter = RailPair(outline, frame, rails, -0.5 - offset);
                Site[] rightOuter = RailPair(outline, frame, rails, 0.5 + offset);
                if (leftOuter != null && rightOuter != null) return PairedLayout(leftOuter, rightOuter);
                Site[] leftInner = i == 0 ? leftOuter : RailPair(outline, frame, rails, -0.5 + offset);
                Site[] rightInner = i == 0 ? rightOuter : RailPair(outline, frame, rails, 0.5 - offset);
                if (leftInner != null && rightInner != null) return PairedLayout(leftInner, rightInner);
                first = first ?? leftOuter ?? leftInner;
                second = second ?? rightOuter ?? rightInner;
            }

            if (first == null || second == null)
            {
                // Where one edge has teeth or other short features, use the long rail and safe end faces.
                var endFaces = straight.Where(site => site.RunLength >= 4 * mm &&
                    Math.Abs(site.Run.Direction * axis) <= 0.35).ToArray();
                Site left = BestEnd(frame, endFaces, -1);
                Site right = BestEnd(frame, endFaces, 1);
                if (left == null || right == null) return null;
                first = new[] { left, right };
                second = straight.Where(site => railPieces.Contains(site.Piece) && site.RunLength >= 1.2 * halfLength)
                    .GroupBy(site => site.Run).OrderByDescending(group => group.First().RunLength)
                    .Select(group => new[] { NearDivision(group, 1.0 / 3), NearDivision(group, 2.0 / 3) })
                    .FirstOrDefault(pair => pair.All(site => site != null));
                if (second == null) return null;
            }

            return PairedLayout(first, second);
        }

        private static Layout PairedLayout(Site[] first, Site[] second)
        {
            var layout = new Layout();
            layout.Groups.Add(first);
            layout.Groups.Add(second);
            return layout;
        }

        private Site[] RailPair(Outline outline, PartFrame frame, Piece[] rails, double station)
        {
            Site low = null, high = null;
            foreach (Piece piece in rails)
            {
                double start = Along(frame, frame.Coordinates(piece.Start.Point));
                double end = Along(frame, frame.Coordinates(piece.Finish.Point));
                double position = (station - start) / (end - start);
                if (!(position >= 0 && position <= 1)) continue;
                Site site = MakeSite(piece, position * piece.Length, frame, widthMm);
                if (site == null) continue;
                double across = Across(frame, site.At);
                // Tabs can move the bounding-box center past a rail. Compare the two actual edges at this station.
                if (low == null || across < Across(frame, low.At)) low = site;
                if (high == null || across > Across(frame, high.At)) high = site;
            }
            if (low == null || high == null || low.Node.Center.DistanceTo(high.Node.Center) < 2 * mm) return null;
            using (var section = new LineCurve(low.Node.Center, high.Node.Center))
            using (var hits = Intersection.CurveCurve(section, outline.Boundary, join, join))
            {
                if (hits == null || hits.Any(hit => !hit.IsPoint ||
                    (hit.PointA.DistanceTo(low.Node.Center) > join * 2 && hit.PointA.DistanceTo(high.Node.Center) > join * 2))) return null;
                if (outline.Boundary.Contains(section.PointAtNormalizedLength(0.5), outline.Plane, join) != PointContainment.Inside)
                    return null;
            }
            return new[] { low, high };
        }

        private static Site BestEnd(PartFrame frame, IEnumerable<Site> sites, int side)
        {
            return sites.Where(site => side * Along(frame, site.At) >= 0.85)
                .OrderBy(site => Math.Abs(site.RunAt / site.RunLength - 0.5) + 2 * (1 - side * Along(frame, site.At))).FirstOrDefault();
        }

        private static Site NearDivision(IEnumerable<Site> sites, double fraction)
        {
            return sites.Where(site => Math.Abs(site.RunAt / site.RunLength - fraction) <= 0.12)
                .OrderBy(site => Math.Abs(site.RunAt / site.RunLength - fraction)).FirstOrDefault();
        }
    }
}
