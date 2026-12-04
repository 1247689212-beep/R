using System;
using System.Collections.Generic;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace WoodNest
{
    internal static class PartNumbers
    {
        internal const string Number = "WoodNest.Number";
        private const string Masks = "3F065B4F666D7D077F6F77";
        private static readonly int[,] Segments = { { 0, 0, 1, 0 }, { 1, 0, 1, 1 }, { 1, 1, 1, 2 },
            { 0, 2, 1, 2 }, { 0, 1, 0, 2 }, { 0, 0, 0, 1 }, { 0, 1, 1, 1 } };

        private sealed class Cell
        {
            internal Point3d Center;
            internal double X, Y, Distance, Bound;
            internal int Serial;
        }

        private static double Clearance(Point3d point, Curve[] boundaries, Curve[] marks, double tol)
        {
            bool inside = boundaries[0].Contains(point, Plane.WorldXY, tol) == PointContainment.Inside &&
                boundaries.Skip(1).All(hole => hole.Contains(point, Plane.WorldXY, tol) == PointContainment.Outside);
            double distance = double.MaxValue;
            foreach (var curve in boundaries.Concat(marks))
            {
                double t;
                if (curve.ClosestPoint(point, out t))
                    distance = Math.Min(distance, point.DistanceTo(curve.PointAt(t)));
            }
            return inside ? distance : -distance;
        }

        internal static Point3d VisualCenter(Curve[] boundaries, Curve[] marks, double tolerance, out double radius)
        {
            // Branch and bound by the maximum possible improvement over the cell center (polylabel).
            var box = boundaries[0].GetBoundingBox(true);
            var queue = new SortedSet<Cell>(Comparer<Cell>.Create((a, b) =>
                a.Bound == b.Bound ? a.Serial.CompareTo(b.Serial) : a.Bound.CompareTo(b.Bound)));
            int serial = 0;
            Func<double, double, double, double, Cell> cell = (x, y, dx, dy) =>
            {
                var point = new Point3d(x, y, 0);
                double d = Clearance(point, boundaries, marks, tolerance);
                return new Cell { Center = point, X = dx, Y = dy, Distance = d, Bound = d + Math.Sqrt(dx * dx + dy * dy), Serial = serial++ };
            };
            var best = cell(box.Center.X, box.Center.Y, box.Diagonal.X / 2, box.Diagonal.Y / 2);
            queue.Add(best);
            for (int i = 0; queue.Count > 0 && i < 1024; i++)
            {
                var current = queue.Max;
                queue.Remove(current);
                if (current.Distance > best.Distance) best = current;
                if (current.Bound - best.Distance <= 4 * tolerance) break;
                bool splitX = current.X >= current.Y;
                double dx = splitX ? current.X / 2 : current.X;
                double dy = splitX ? current.Y : current.Y / 2;
                double x = splitX ? dx : 0, y = splitX ? 0 : dy;
                queue.Add(cell(current.Center.X - x, current.Center.Y - y, dx, dy));
                queue.Add(cell(current.Center.X + x, current.Center.Y + y, dx, dy));
            }
            radius = best.Distance;
            return best.Center;
        }

        internal static List<Line> Strokes(string code, Curve[] boundaries, Curve[] marks, double unit, double reserve)
        {
            double radius;
            Point3d center = VisualCenter(boundaries, marks, .02 * unit, out radius);
            double length = 1.45 * (code.Length - 1) + 1;
            double step = Math.Min(1.5 * unit, (radius - reserve) / Math.Sqrt(length * length / 4 + 1));
            var lines = new List<Line>();
            if (step < .45 * unit) return lines;
            for (int i = 0; i < code.Length; i++)
            {
                int index = code[i] == 'A' ? 10 : code[i] - '0';
                int mask = Convert.ToInt32(Masks.Substring(index * 2, 2), 16);
                for (int edge = 0; edge < 7; edge++)
                    if ((mask & (1 << edge)) != 0)
                    {
                        double x = center.X + (i * 1.45 - length / 2) * step;
                        lines.Add(new Line(new Point3d(x + Segments[edge, 0] * step, center.Y + (1 - Segments[edge, 1]) * step, 0),
                            new Point3d(x + Segments[edge, 2] * step, center.Y + (1 - Segments[edge, 3]) * step, 0)));
                    }
            }
            return lines;
        }

        internal static IEnumerable<Curve> OriginalStrokes(RhinoObject original, Transform? inverse, RhinoObject arranged,
            List<Line> lines, double unit)
        {
            if (inverse.HasValue)
            {
                double z = arranged.Geometry.GetBoundingBox(true).Max.Z + .01 * unit;
                var transform = inverse.Value * Transform.Translation(0, 0, z);
                var mapped = lines.ToArray();
                for (int i = 0; i < mapped.Length; i++) mapped[i].Transform(transform);
                var borrowed = original.Geometry as Brep;
                var extrusion = original.Geometry as Extrusion;
                var shape3d = borrowed ?? (extrusion == null ? null : extrusion.ToBrep());
                try
                {
                    if (shape3d != null && mapped.Any(line => new[] { 0d, .5, 1d }.Any(t =>
                    {
                        var point = line.PointAt(t);
                        var surface = shape3d.ClosestPoint(point);
                        return !surface.IsValid || point.DistanceTo(surface) > .03 * unit;
                    }))) yield break;
                    foreach (var line in mapped) yield return new LineCurve(line);
                }
                finally { if (borrowed == null && shape3d != null) shape3d.Dispose(); }
                yield break;
            }
            // A curved original has no affine inverse. Place the paired code on its outer cylinder.
            var shape = original.Geometry as Brep;
            if (shape == null) yield break;
            Cylinder cylinder;
            BrepFace face = null;
            double radius = 0;
            foreach (var f in shape.Faces)
                if (f.TryGetCylinder(out cylinder, .002 * unit) && cylinder.Radius > radius)
                {
                    radius = cylinder.Radius;
                    face = f;
                }
            if (face == null) yield break;
            var origin = face.PointAt(face.Domain(0).Mid, face.Domain(1).Mid);
            Vector3d normal = face.NormalAt(face.Domain(0).Mid, face.Domain(1).Mid);
            if (!normal.Unitize()) yield break;
            var plane = new Plane(origin, normal);
            var center = BoundingBox.Empty;
            foreach (var line in lines) { center.Union(line.From); center.Union(line.To); }
            var result = new List<Curve>();
            foreach (var stroke in lines)
            {
                var points = new Point3d[9];
                for (int i = 0; i < points.Length; i++)
                {
                    var p = stroke.PointAt(i / 8.0) - center.Center;
                    double u, v;
                    if (!face.ClosestPoint(plane.PointAt(p.X, p.Y), out u, out v) ||
                        face.IsPointOnFace(u, v) != PointFaceRelation.Interior)
                    {
                        foreach (var line in result) line.Dispose();
                        yield break;
                    }
                    points[i] = face.PointAt(u, v);
                }
                result.Add(new PolylineCurve(points));
            }
            foreach (var curve in result) yield return curve;
        }
    }
}
