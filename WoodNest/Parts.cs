using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Collections;
using Rhino.Geometry.Intersect;

namespace WoodNest
{
    internal sealed class Part
    {
        internal Rhino.DocObjects.RhinoObject Input;
        internal double Stock;
        internal string SearchIssue;
        internal string LastSearchFailure;
        internal const double Tolerance = 0.002; // millimeters
        internal const double Chord = 0.05;
        internal int Number, Type;
        internal Point3d Origin;
        internal Curve[] Loops;
        internal Polyline[] Polygons;
        internal BoundingBox Box, AxisBox;
        internal double Area;
        internal bool Approximate;
        internal double? OrthogonalAxis;
        internal readonly List<BoardMark> Marks = new List<BoardMark>();
    }

    internal sealed class Inventory
    {
        private sealed class Outline
        {
            internal Curve Curve;
            internal BoundingBox Bounds;
            internal double Z, Area;
            internal int Parent = -1, Depth, Number;
        }

        internal static Part[] Read(GeometryBase[] selection, double mm, bool inferHoles)
        {
            return ReadTolerant(selection, mm, inferHoles, null);
        }

        internal static Part[] ReadTolerant(GeometryBase[] selection, double mm, bool inferHoles, IDictionary<int, string> rejected)
        {
            return ReadLinked(selection, mm, inferHoles, rejected, null, null);
        }

        internal static Part[] ReadLinked(GeometryBase[] selection, double mm, bool inferHoles,
            IDictionary<int, string> rejected, string[] keys, string[] roles)
        {
            MachiningCurves.RequireUiThread();
            var loose = new List<Outline>();
            var parts = new List<Part>();
            var failed = new List<Curve>();
            try
            {
                var handled = new HashSet<int>();
                if (keys != null)
                    foreach (var group in Enumerable.Range(0, keys.Length).Where(i => keys[i] != null &&
                        (roles[i] == MachiningCurves.Outer || roles[i] == MachiningCurves.Hole)).GroupBy(i => keys[i]))
                    {
                        int[] indices = group.OrderBy(i => roles[i] != MachiningCurves.Outer).ToArray();
                        handled.UnionWith(indices);
                        var loops = new Curve[indices.Length];
                        try
                        {
                            if (indices.Count(i => roles[i] == MachiningCurves.Outer) != 1)
                                throw new InvalidOperationException("已分层刀线缺少唯一的外轮廓。");
                            for (int i = 0; i < indices.Length; i++) loops[i] = Flatten(selection[indices[i]] as Curve, mm);
                            var owned = loops;
                            loops = null;
                            parts.Add(FromProfiles(indices[0] + 1, owned));
                        }
                        catch (Exception ex)
                        {
                            if (ex is OperationCanceledException || ex is OutOfMemoryException || ex is AccessViolationException) throw;
                            foreach (int i in indices) Reject(rejected, i + 1, ex.Message);
                        }
                        finally { if (loops != null) foreach (Curve loop in loops) if (loop != null) loop.Dispose(); }
                    }
                for (int i = 0; i < selection.Length; i++)
                {
                    if (handled.Contains(i)) continue;
                    var curve = selection[i] as Curve;
                    Curve flat = null;
                    try
                    {
                        if (curve == null)
                        {
                            int featureSide;
                            parts.Add(ReadBoard(selection[i], mm, i + 1, out featureSide, true));
                        }
                        else
                        {
                            flat = Flatten(curve, mm);
                            loose.Add(new Outline { Curve = flat, Bounds = flat.GetBoundingBox(true),
                                Z = curve.GetBoundingBox(true).Min.Z * mm,
                                Area = Area(flat), Number = i + 1 });
                            flat = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (ex is OperationCanceledException || ex is OutOfMemoryException || ex is AccessViolationException) throw;
                        Reject(rejected, i + 1, ex.Message);
                        if (curve != null && inferHoles) failed.Add(curve);
                    }
                    finally { if (flat != null) flat.Dispose(); }
                }

                var ordered = loose.OrderByDescending(o => o.Area).ToArray();
                var suspect = SuspectParents(failed, mm).ToArray();
                using (var containing = new RTree())
                {
                    for (int i = 0; inferHoles && i < ordered.Length; i++)
                    {
                        Outline inner = ordered[i];
                        if (suspect.Any(b => Math.Abs(b.Min.Z - inner.Z) <= Part.Tolerance &&
                            (ContainsXY(b, inner.Bounds) || ContainsXY(inner.Bounds, b))))
                            Reject(rejected, inner.Number, "轮廓与无效的同高轮廓存在包容关系，需确认套料件及其内孔。");
                        var candidates = new List<int>();
                        containing.Search(inner.Bounds, (sender, e) => candidates.Add(e.Id));
                        foreach (int j in candidates.OrderByDescending(index => index))
                        {
                            Outline outer = ordered[j];
                            if (outer.Area - inner.Area <= 1e-8 || Math.Abs(inner.Z - outer.Z) > Part.Tolerance ||
                                !outer.Bounds.Contains(inner.Bounds)) continue;
                            try
                            {
                                if (Relationship(inner.Curve, outer.Curve) != RegionContainment.AInsideB) continue;
                            }
                            catch (InvalidOperationException ex)
                            {
                                Reject(rejected, outer.Number, ex.Message);
                                Reject(rejected, inner.Number, ex.Message);
                                continue;
                            }
                            inner.Parent = j;
                            inner.Depth = outer.Depth + 1;
                            break;
                        }
                        containing.Insert(inner.Bounds, i);
                    }
                }

                var children = ordered.ToLookup(o => o.Parent);
                for (int i = 0; i < ordered.Length; i++)
                {
                    var outer = ordered[i];
                    if (outer.Depth % 2 != 0) continue;
                    var members = new[] { outer }.Concat(children[i]).ToArray();
                    if (rejected != null && (members.Any(o => rejected.ContainsKey(o.Number)) ||
                        (outer.Parent >= 0 && rejected.ContainsKey(ordered[outer.Parent].Number))))
                    {
                        foreach (var o in members)
                            if (!rejected.ContainsKey(o.Number)) Reject(rejected, o.Number, "所属零件的外轮廓或内孔未通过检查。");
                        continue;
                    }
                    var loops = members.Select(o => o.Curve).ToArray();
                    foreach (var o in members) o.Curve = null;
                    try { parts.Add(FromProfiles(outer.Number, loops)); }
                    catch (Exception ex)
                    {
                        if (ex is OperationCanceledException || ex is OutOfMemoryException || ex is AccessViolationException) throw;
                        foreach (var o in members) Reject(rejected, o.Number, ex.Message);
                    }
                }
                var result = parts.OrderBy(p => p.Number).ToArray();
                AssignTypes(result);
                return result;
            }
            catch
            {
                foreach (var part in parts) foreach (var loop in part.Loops) loop.Dispose();
                throw;
            }
            finally { foreach (var o in loose) if (o.Curve != null) o.Curve.Dispose(); }
        }

        private static void Reject(IDictionary<int, string> rejected, int number, string message)
        {
            if (rejected == null) throw new InvalidOperationException("所选对象 " + number + "。 " + message);
            rejected[number] = message;
        }

        private static IEnumerable<BoundingBox> SuspectParents(IEnumerable<Curve> failed, double mm)
        {
            foreach (var curve in failed)
            {
                BoundingBox b;
                try { b = curve.GetBoundingBox(true); }
                catch (InvalidOperationException) { continue; }
                catch (ArgumentException) { continue; }
                if (!b.IsValid || b.Diagonal.Z * mm > Part.Tolerance) continue;
                if (b.Diagonal.X * mm > Part.Tolerance && b.Diagonal.Y * mm > Part.Tolerance)
                    yield return new BoundingBox(b.Min * mm, b.Max * mm);
            }
        }

        private static bool ContainsXY(BoundingBox a, BoundingBox b)
        {
            return a.Min.X <= b.Min.X && a.Min.Y <= b.Min.Y && a.Max.X >= b.Max.X && a.Max.Y >= b.Max.Y;
        }

        internal static void AssignTypes(Part[] parts)
        {
            var types = new Dictionary<string, int>();
            var reused = new Dictionary<Polyline[], int>();
            foreach (var part in parts)
            {
                int id;
                if (!reused.TryGetValue(part.Polygons, out id))
                {
                    string key = ShapeKey(part.Polygons);
                    if (!types.TryGetValue(key, out id)) types.Add(key, id = types.Count + 1);
                    reused.Add(part.Polygons, id);
                }
                part.Type = id;
            }
        }

        internal static Part ReadPart(GeometryBase geometry, double mm, int number)
        {
            int featureSide;
            return ReadBoard(geometry, mm, number, out featureSide);
        }

        internal static Part ReadBoard(GeometryBase geometry, double mm, int number, out int featureSide, bool includeMarks = false)
        {
            featureSide = 0;
            try { return FromProfiles(number, Profiles(geometry, mm)); }
            catch (InvalidOperationException)
            {
                Curve[] engraving;
                var section = BoardSections.Read(geometry, Part.Tolerance / mm, out engraving, out featureSide);
                try
                {
                    if (featureSide == 0 && engraving.Length == 0) throw;
                    var flat = FlattenOwned(section.Select(c => c.DuplicateCurve()), mm);
                    var part = FromProfiles(number, flat);
                    try
                    {
                        var move = Transform.Translation(-part.Origin.X, -part.Origin.Y, 0) *
                            Transform.Scale(Point3d.Origin, mm) * Transform.PlanarProjection(Plane.WorldXY);
                        foreach (var detail in includeMarks ? engraving : new Curve[0])
                        {
                            var copy = detail.DuplicateCurve();
                            if (!copy.Transform(move) || !copy.IsValid) { copy.Dispose(); throw new InvalidOperationException("浅雕刻二维投影失败。"); }
                            Point3d[] preview = null; Polyline points;
                            using (var proxy = copy.ToPolyline(Part.Chord, Math.PI / 36, 0, 0))
                                if (proxy != null && proxy.TryGetPolyline(out points)) preview = points.ToArray();
                            part.Marks.Add(new BoardMark { Curve = copy, Color = System.Drawing.Color.Lime, Preview = preview });
                        }
                        return part;
                    }
                    catch
                    {
                        foreach (var c in part.Loops) c.Dispose();
                        foreach (var mark in part.Marks) mark.Curve.Dispose();
                        throw;
                    }
                }
                finally
                {
                    foreach (var curve in section.Concat(engraving)) curve.Dispose();
                }
            }
        }

        internal static Part FromProfiles(int number, Curve[] curves)
        {
            try { return Make(number, curves); }
            catch
            {
                foreach (var curve in curves) if (curve != null) curve.Dispose();
                throw;
            }
        }

        private static Curve[] Profiles(GeometryBase g, double mm)
        {
            var extrusion = g as Extrusion;
            if (extrusion != null && !extrusion.IsMiteredAtStart && !extrusion.IsMiteredAtEnd &&
                Vertical(extrusion.PathTangent))
                return FlattenOwned(Enumerable.Range(0, extrusion.ProfileCount).Select(i => extrusion.Profile3d(i, 0)), mm);

            var surface = g as Surface;
            if (surface == null) return ProfilesOfBoard(g, mm);
            using (var brep = surface.ToBrep()) return ProfilesOfBoard(brep, mm);
        }

        private static Curve[] ProfilesOfBoard(GeometryBase g, double mm)
        {
            double tolerance = Part.Tolerance / mm;
            var brep = g as Brep;
            if (brep != null)
            {
                var caps = new List<BrepFace>();
                double height = brep.GetBoundingBox(true).Diagonal.Z;
                foreach (var face in brep.Faces)
                {
                    Plane plane;
                    if (face.TryGetPlane(out plane, tolerance))
                    {
                        if (Vertical(plane.Normal)) caps.Add(face);
                        else if (!VerticalWithin(plane.Normal, height, tolerance, false))
                        {
                            caps.Clear();
                            break;
                        }
                    }
                    else if (!StraightWall(face, height, tolerance))
                    {
                        caps.Clear();
                        break;
                    }
                }
                bool flat = brep.Faces.Count == 1 && caps.Count == 1;
                if (flat || (brep.IsSolid && caps.Count == 2 && brep.Edges.All(edge =>
                {
                    var diagonal = edge.GetBoundingBox(true).Diagonal;
                    return diagonal.Z <= tolerance
                        ? edge.AdjacentFaces().Any(i => caps.Any(f => f.FaceIndex == i))
                        : Math.Abs(diagonal.X) <= tolerance && Math.Abs(diagonal.Y) <= tolerance;
                })))
                {
                    // A one-face planar part or a verified straight prism. For prisms
                    // compare both caps after projection, including the cutouts.
                    var top = FlattenOwned(FaceLoops(caps[0], tolerance), mm);
                    if (flat) return top;
                    try
                    {
                        var bottom = FlattenOwned(FaceLoops(caps[1], tolerance), mm);
                        try
                        {
                            if (top.Length > 0 && top.Length == bottom.Length && SameCurve(top[0], bottom[0]) &&
                                top.Skip(1).All(x => bottom.Skip(1).Any(y => SameCurve(x, y))))
                            {
                                var result = top;
                                top = null;
                                return result;
                            }
                        }
                        finally { foreach (var curve in bottom) curve.Dispose(); }
                    }
                    finally { if (top != null) foreach (var curve in top) curve.Dispose(); }
                }
            }
            throw new InvalidOperationException("请选择水平闭合曲线、平面零件或沿世界 Z 轴直拉伸的零件。");
        }

        internal static void CheckProfiles(GeometryBase geometry, double mm)
        {
            var curves = Profiles(geometry, mm);
            try { CheckHoles(0, curves); }
            finally { foreach (var curve in curves) curve.Dispose(); }
        }

        private static Curve[] FlattenOwned(IEnumerable<Curve> raw, double mm)
        {
            var flat = new List<Curve>();
            try
            {
                foreach (var source in raw)
                    using (source) flat.Add(Flatten(source, mm));
                return flat.ToArray();
            }
            catch
            {
                foreach (var curve in flat) curve.Dispose();
                throw;
            }
        }

        private static bool Vertical(Vector3d v)
        {
            return v.Unitize() && Math.Abs(v.X) < 1e-9 && Math.Abs(v.Y) < 1e-9;
        }

        private static bool VerticalWithin(Vector3d vector, double height, double tolerance, bool axis)
        {
            double xy = Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y);
            double z = Math.Abs(vector.Z);
            return axis ? height * xy <= tolerance * z : height * z <= tolerance * xy;
        }

        private static bool StraightWall(BrepFace face, double height, double tolerance)
        {
            Cylinder cylinder;
            if (face.TryGetCylinder(out cylinder, tolerance) && VerticalWithin(cylinder.Axis, height, tolerance, true))
                return true;

            using (var surface = face.ToNurbsSurface())
            {
                if (surface == null) return false;
                var points = surface.Points;
                return VerticallyRuled(points, false, tolerance) || VerticallyRuled(points, true, tolerance);
            }
        }

        private static bool VerticallyRuled(NurbsSurfacePointList points, bool alongU, double tolerance)
        {
            int length = alongU ? points.CountU : points.CountV;
            int rows = alongU ? points.CountV : points.CountU;
            Func<int, int, ControlPoint> at = (row, i) => alongU ? points.GetControlPoint(i, row) : points.GetControlPoint(row, i);
            // Constant XY within each rail and separable rational weights make the
            // projected NURBS independent of the rail parameter, including its interior.
            var first = at(0, 0);
            if (first.Weight <= 0) return false;
            for (int j = 0; j < rows; j++)
            {
                var origin = at(j, 0);
                if (origin.Weight <= 0) return false;
                for (int i = 1; i < length; i++)
                {
                    var point = at(j, i);
                    double dx = point.Location.X - origin.Location.X;
                    double dy = point.Location.Y - origin.Location.Y;
                    double reference = at(0, i).Weight / first.Weight;
                    if (reference <= 0 || point.Weight <= 0 || dx * dx + dy * dy > tolerance * tolerance ||
                        Math.Abs(point.Weight / origin.Weight / reference - 1) > 1e-9)
                        return false;
                }
            }
            return true;
        }

        private static bool SameCurve(Curve a, Curve b)
        {
            var boundsA = a.GetBoundingBox(true);
            var boundsB = b.GetBoundingBox(true);
            if (Math.Abs(a.GetLength() - b.GetLength()) > Part.Tolerance ||
                boundsA.Min.DistanceTo(boundsB.Min) > Part.Tolerance ||
                boundsA.Max.DistanceTo(boundsB.Max) > Part.Tolerance)
                return false;
            double max, ta, tb, min, ua, ub;
            if (Curve.GetDistancesBetweenCurves(a, b, Part.Tolerance / 4, out max, out ta, out tb,
                out min, out ua, out ub) && max <= Part.Tolerance)
                return true;
            // The whole-curve deviation can pair distant branches of near-identical concave caps.
            // The walls and rails are already checked. Confirm both caps independently at fine samples.
            return SamplesOn(a, b) && SamplesOn(b, a);
        }

        private static bool SamplesOn(Curve source, Curve target)
        {
            using (var poly = source.ToPolyline(Part.Tolerance / 8, Math.PI / 36, 0, .5))
            {
                Polyline points;
                if (poly == null || !poly.TryGetPolyline(out points)) return false;
                foreach (var point in points)
                {
                    double t;
                    if (!target.ClosestPoint(point, out t, Part.Tolerance) ||
                        point.DistanceTo(target.PointAt(t)) > Part.Tolerance) return false;
                }
                return true;
            }
        }

        private static IEnumerable<Curve> FaceLoops(BrepFace face, double tolerance)
        {
            return face.Loops.OrderBy(loop => loop.LoopType == BrepLoopType.Outer ? 0 : 1).Select(loop =>
            {
                using (var raw = loop.To3dCurve())
                {
                    if (raw == null || raw.GetBoundingBox(true).Diagonal.Z > tolerance)
                        throw new InvalidOperationException("端面边界超出平面公差。");
                    Curve planar = Curve.ProjectToPlane(raw, Plane.WorldXY);
                    if (planar != null && planar.IsValid && planar.IsClosed) return planar;
                    if (planar != null) planar.Dispose();
                    var edges = raw.DuplicateSegments();
                    try
                    {
                        if (edges.All(edge => edge.Transform(Transform.PlanarProjection(Plane.WorldXY))) &&
                            edges.Length > 1 && Enumerable.Range(0, edges.Length).All(i =>
                                edges[i].PointAtEnd.DistanceTo(edges[(i + 1) % edges.Length].PointAtStart) <= tolerance))
                        {
                            var joined = Curve.JoinCurves(edges, tolerance, true);
                            if (joined.Length == 1 && joined[0].IsValid && joined[0].IsClosed) return joined[0];
                            foreach (var curve in joined) curve.Dispose();
                        }
                    }
                    finally { foreach (var edge in edges) edge.Dispose(); }
                    throw new InvalidOperationException("端面接缝未能在公差内闭合。");
                }
            });
        }

        private static Curve Flatten(Curve c, double mm)
        {
            if (!MachiningCurves.IsGeometrySafe(c, Part.Tolerance / mm))
                throw new InvalidOperationException("轮廓缺失、退化或坐标无效。");
            var bb = c.GetBoundingBox(true);
            if (!bb.IsValid) throw new InvalidOperationException("轮廓几何无效。");
            if ((bb.Max.Z - bb.Min.Z) * mm > Part.Tolerance)
                throw new InvalidOperationException("轮廓尚未铺平到世界 XY 方向。");
            Curve copy = null;
            try
            {
                Polyline points;
                if (c is PolylineCurve && c.TryGetPolyline(out points))
                {
                    int count = points.Count;
                    points.DeleteShortSegments(0.00001 / mm);
                    if (points.Count != count) copy = new PolylineCurve(points);
                }
                if (copy == null) copy = c.DuplicateCurve();
                if (copy == null || !copy.IsValid ||
                    !copy.Transform(Transform.PlanarProjection(Plane.WorldXY)) ||
                    !copy.Transform(Transform.Scale(Point3d.Origin, mm)))
                    throw new InvalidOperationException("轮廓无效或无法投影。");
                bool repaired = !copy.IsClosed;
                if (repaired)
                {
                    double gap = copy.PointAtStart.DistanceTo(copy.PointAtEnd);
                    if (gap > Part.Tolerance)
                        throw new InvalidOperationException("轮廓必须闭合。请先连接开线。");
                    if (gap <= 1e-10)
                    {
                        if (!copy.MakeClosed(Part.Tolerance))
                            throw new InvalidOperationException("轮廓微缝无法安全闭合。");
                    }
                    else
                    {
                        var closed = new PolyCurve();
                        try
                        {
                            using (var seam = new LineCurve(copy.PointAtEnd, copy.PointAtStart))
                                if (!closed.Append(copy) || !closed.Append(seam) || !closed.IsClosed || !closed.IsValid)
                                    throw new InvalidOperationException("轮廓微缝无法安全闭合。");
                            copy.Dispose();
                            copy = closed;
                            closed = null;
                        }
                        finally { if (closed != null) closed.Dispose(); }
                    }
                }
                using (var intersections = Intersection.CurveSelf(copy, repaired ? 0.000001 : Part.Tolerance))
                    if (intersections == null || intersections.Count > 0)
                        throw new InvalidOperationException("轮廓存在自交或重叠。");
                var result = copy;
                copy = null;
                return result;
            }
            finally { if (copy != null) copy.Dispose(); }
        }

        private static double Area(Curve curve)
        {
            using (var mass = AreaMassProperties.Compute(curve))
            {
                if (mass == null || mass.Area <= 0)
                    throw new InvalidOperationException("轮廓没有有效面积。");
                return mass.Area;
            }
        }

        internal static RegionContainment Relationship(Curve a, Curve b)
        {
            return Curve.PlanarClosedCurveRelationship(a, b, Plane.WorldXY, Part.Tolerance / 4);
        }

        private static void CheckHoles(int number, Curve[] loops)
        {
            if (loops.Length == 0) throw new InvalidOperationException("没有可用的板面轮廓。");
            var bounds = loops.Select(c => c.GetBoundingBox(true)).ToArray();
            for (int i = 1; i < loops.Length; i++)
                if (!bounds[0].Contains(bounds[i]) || Relationship(loops[i], loops[0]) != RegionContainment.AInsideB ||
                    Enumerable.Range(1, i - 1).Any(j => BoundingBox.Intersection(bounds[j], bounds[i]).IsValid &&
                        Relationship(loops[j], loops[i]) != RegionContainment.Disjoint))
                    throw new InvalidOperationException("对象 " + number + " 的内轮廓相交或未严格包含。");
        }

        private static Part Make(int number, Curve[] loops)
        {
            if (loops == null || loops.Length == 0 || loops.Any(loop => !MachiningCurves.IsGeometrySafe(loop, Part.Tolerance, true)))
                throw new InvalidOperationException("排样轮廓无效、退化或坐标非有限值。");
            CheckHoles(number, loops);
            var start = loops[0].GetBoundingBox(true).Min;
            var move = Transform.Translation(-start.X, -start.Y, 0);
            for (int i = 0; i < loops.Length; i++)
            {
                loops[i].Transform(move);
                MachiningCurves.Orient(loops[i], i != 0);
            }
            var part = new Part { Number = number, Origin = start, Loops = loops, Box = loops[0].GetBoundingBox(true),
                Area = Area(loops[0]) - loops.Skip(1).Sum(loop => Area(loop)) };
            part.Polygons = loops.Select(loop =>
            {
                Polyline p;
                if (!loop.TryGetPolyline(out p))
                {
                    part.Approximate = true;
                    using (var poly = loop.ToPolyline(Part.Chord, Math.PI / 36, 0, 0))
                    {
                        if (poly == null || !poly.TryGetPolyline(out p))
                            throw new InvalidOperationException("对象 " + number + " 的轮廓采样失败。");
                    }
                }
                if (p.Count < 4 || p[0].DistanceTo(p[p.Count - 1]) > Part.Tolerance)
                    throw new InvalidOperationException("对象 " + number + " 的多边形无效。");
                p[p.Count - 1] = p[0];
                // Clean short/duplicate proxy segments, retaining the precision curve for final output.
                p.DeleteShortSegments(0.00001);
                p.MergeColinearSegments(1e-9, true);
                if (p.Count < 4 || !p.IsClosed || p.Any(point => !point.IsValid))
                    throw new InvalidOperationException("对象 " + number + " 的多边形在清理后退化。");
                if (loop.ClosedCurveOrientation() == CurveOrientation.Clockwise) p.Reverse();
                return p;
            }).ToArray();
            part.OrthogonalAxis = FindOrthogonalAxis(part.Polygons[0]);
            double angle = part.OrthogonalAxis.GetValueOrDefault();
            part.AxisBox = Math.Abs(angle) < 1e-10 ? part.Box :
                loops[0].GetBoundingBox(Transform.Rotation(-angle, Vector3d.ZAxis, Point3d.Origin));
            return part;
        }

        private static double? FindOrthogonalAxis(Polyline outline)
        {
            var edges = Enumerable.Range(0, outline.Count - 1)
                .Select(i => outline[i + 1] - outline[i]).ToArray();
            var longest = edges.Aggregate((a, b) => a.SquareLength >= b.SquareLength ? a : b);
            double quarterTurn = Math.PI / 2;
            double angle = Math.IEEERemainder(Math.Atan2(longest.Y, longest.X), quarterTurn);
            double aligned = edges.Where(edge => Math.Abs(Math.IEEERemainder(
                Math.Atan2(edge.Y, edge.X) - angle, quarterTurn)) <= Math.PI / 90).Sum(edge => edge.Length);
            double perimeter = edges.Sum(edge => edge.Length);
            double c = Math.Cos(angle), s = Math.Sin(angle);
            var x = outline.Select(p => p.X * c + p.Y * s).ToArray();
            var y = outline.Select(p => p.Y * c - p.X * s).ToArray();
            double width = x.Max() - x.Min(), height = y.Max() - y.Min();
            bool strip = Math.Max(width, height) >= 2.5 * Math.Min(width, height);
            return aligned >= perimeter * (strip ? .58 : .82) ? angle : (double?)null;
        }

        // Compare ordered outlines after rigid rotations. Hole offsets are part of the key.
        private static string ShapeKey(Polyline[] loops)
        {
            var outer = loops[0];
            var lengths = Enumerable.Range(0, outer.Count - 1).Select(i => outer[i].DistanceTo(outer[i + 1])).ToArray();
            double longest = lengths.Max();
            var candidates = Enumerable.Range(0, lengths.Length).Where(i => longest - lengths[i] <= .015).ToArray();
            // This label groups output for convenience. Bound the candidate frames even on finely sampled round parts.
            const int limit = 32;
            string best = null;
            for (int k = 0; k < Math.Min(candidates.Length, limit); k++)
            {
                int i = candidates.Length <= limit ? candidates[k] : candidates[(int)((long)k * candidates.Length / limit)];
                var edge = outer[i + 1] - outer[i];
                if (!edge.Unitize()) continue;
                var origin = outer[i];
                var points = loops.Select(poly => Enumerable.Range(0, poly.Count - 1).Select(j =>
                {
                    var d = poly[j] - origin;
                    return Math.Round((d.X * edge.X + d.Y * edge.Y) * 50).ToString(CultureInfo.InvariantCulture) +
                        "," + Math.Round((d.Y * edge.X - d.X * edge.Y) * 50).ToString(CultureInfo.InvariantCulture);
                }).ToArray()).ToArray();
                var key = string.Join(";", points[0].Skip(i).Concat(points[0].Take(i))) + "|" +
                    string.Join("|", points.Skip(1).Select(CanonicalLoop).OrderBy(s => s, StringComparer.Ordinal));
                if (best == null || string.CompareOrdinal(key, best) < 0) best = key;
            }
            return best;
        }

        private static string CanonicalLoop(string[] points)
        {
            int first = 0, second = 1, length = points.Length, offset = 0;
            while (first < length && second < length && offset < length)
            {
                int comparison = string.CompareOrdinal(points[(first + offset) % length], points[(second + offset) % length]);
                if (comparison == 0) { offset++; continue; }
                if (comparison > 0)
                {
                    first += offset + 1;
                    if (first == second) first++;
                }
                else
                {
                    second += offset + 1;
                    if (second == first) second++;
                }
                offset = 0;
            }
            int start = Math.Min(first, second);
            return string.Join(";", points.Skip(start).Concat(points.Take(start)));
        }
    }
}
