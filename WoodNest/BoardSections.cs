using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodNest
{
    internal static class BoardSections
    {
        internal static Curve[] Read(GeometryBase geometry, double tolerance, out Curve[] marks, out int featureSide)
        {
            MachiningCurves.RequireUiThread();
            marks = new Curve[0];
            featureSide = 0;
            if (!MachiningCurves.IsGeometrySafe(geometry, tolerance, true))
                throw new InvalidOperationException("截面输入无效、退化或坐标非有限值。");
            var borrowed = geometry as Brep;
            var brep = borrowed ?? AsBrep(geometry);
            if (brep == null) throw new InvalidOperationException("需要水平的木板实体或展开中面。");
            var owned = new List<Curve>();
            try
            {
                var box = brep.GetBoundingBox(true);
                if (!box.IsValid) throw new InvalidOperationException("无法测量板厚。");
                double height = box.Diagonal.Z;
                if (height <= tolerance && brep.Faces.Count == 1)
                {
                    var sheet = brep.Faces[0].Loops.Select(loop => loop.To3dCurve()).ToArray();
                    owned.AddRange(sheet);
                    var planar = Project(sheet, tolerance);
                    return planar;
                }
                if (!brep.IsSolid || height <= 12 * tolerance)
                    throw new InvalidOperationException("实体厚度不足以读取可靠的中截面。");

                double inset = 3 * tolerance;
                var middle = At(brep, box.Center.Z, tolerance);
                owned.AddRange(middle);
                var upper = At(brep, box.Max.Z - inset, tolerance);
                owned.AddRange(upper);
                var lower = At(brep, box.Min.Z + inset, tolerance);
                owned.AddRange(lower);
                if (!Same(upper[0], middle[0], tolerance) || !Same(lower[0], middle[0], tolerance) ||
                    middle.Skip(1).Any(hole => !upper.Skip(1).Any(c => Same(hole, c, tolerance)) ||
                        !lower.Skip(1).Any(c => Same(hole, c, tolerance))))
                    throw new InvalidOperationException("上下与中截面的外形或通孔不一致，请确认加工截面。");

                var top = upper.Skip(1).Where(c => !middle.Skip(1).Any(hole => Same(c, hole, tolerance))).ToArray();
                var bottom = lower.Skip(1).Where(c => !middle.Skip(1).Any(hole => Same(c, hole, tolerance))).ToArray();
                if (!HasFloors(brep, top, box.Center.Z, true, tolerance) ||
                    !HasFloors(brep, bottom, box.Center.Z, false, tolerance))
                    throw new InvalidOperationException("检测到变截面结构，无法确认是浅雕刻还是加工孔。");
                featureSide = top.Length.CompareTo(bottom.Length);
                marks = top.Select(c => c.DuplicateCurve()).ToArray();
                foreach (var c in middle) owned.Remove(c);
                return middle;
            }
            finally
            {
                foreach (Curve curve in owned) if (curve != null) curve.Dispose();
                if (borrowed == null) brep.Dispose();
            }
        }

        internal static Guid[] Write(RhinoDoc doc, RhinoObject part)
        {
            Curve[] marks;
            int side;
            var loops = Read(part.Geometry, doc.ModelAbsoluteTolerance, out marks, out side);
            var ids = new List<Guid>();
            var newLayers = new List<int>();
            var engravings = new List<Curve>();
            var attrs = part.Attributes.Duplicate();
            try
            {
                int group = MachiningCurves.GroupOf(doc, part);
                var peers = group < 0 ? new RhinoObject[0] : FlatBoards.Members(part, null);
                foreach (var mark in peers.Where(o => !MachiningCurves.IsAutoNumber(o) && o.Attributes.GetUserString("WoodNest.MarkOwner") == part.Id.ToString() &&
                    o.Attributes.GetUserString("WoodNest.MarkSide") != "back").Select(o => o.Geometry).OfType<Curve>())
                {
                    var copy = MachiningCurves.CleanCopy(mark, doc.ModelAbsoluteTolerance, false);
                    if (copy != null) engravings.Add(copy);
                }
                attrs.ObjectId = Guid.Empty;
                attrs.SetUserString(MachiningCurves.Stage, MachiningCurves.Cut);
                attrs.SetUserString(MachiningCurves.Source, part.Attributes.GetUserString(MachiningCurves.Source) ?? part.Id.ToString());
                attrs.SetUserString("WoodNest.SectionOwner", part.Id.ToString());
                string key = part.Attributes.GetUserString(MachiningCurves.PartKey) ?? Guid.NewGuid().ToString("N");
                attrs.SetUserString(MachiningCurves.PartKey, key);
                attrs.ColorSource = ObjectColorSource.ColorFromLayer;
                for (int i = 0; i < loops.Length; i++)
                {
                    attrs.LayerIndex = Layer(doc, i == 0 ? "WoodNest_03_外轮廓_后切" : "WoodNest_02_内孔_先切",
                        i == 0 ? Color.Black : Color.Red, newLayers);
                    attrs.SetUserString(MachiningCurves.CutRole, i == 0 ? MachiningCurves.Outer : MachiningCurves.Hole);
                    Add(doc, loops[i], attrs, ids);
                }
                var cutting = ids.ToArray();
                attrs.LayerIndex = Layer(doc, "WoodNest_01_雕刻划线", Color.Lime, newLayers);
                attrs.SetUserString(MachiningCurves.CutRole, MachiningCurves.Engraving);
                foreach (var mark in marks.Concat(engravings)) Add(doc, mark, attrs, ids);

                if (group < 0)
                {
                    group = doc.Groups.Add("WoodNestFlattenLink_" + Guid.NewGuid().ToString("N"), new[] { part.Id });
                    if (group < 0) throw new InvalidOperationException("无法为截面建立来源组。");
                }
                MachiningCurves.JoinGroup(doc, group, ids);
                using (var done = part.Attributes.Duplicate())
                {
                    MachiningCurves.SetGroup(doc, done, group);
                    done.SetUserString("WoodNest.SectionId", cutting[0].ToString());
                    if (!doc.Objects.ModifyAttributes(part.Id, done, true)) throw new InvalidOperationException("无法保存截面状态。");
                }
                return cutting;
            }
            catch
            {
                foreach (Guid id in ids) doc.Objects.Delete(id, true);
                foreach (int layer in newLayers) doc.Layers.Delete(layer, true);
                throw;
            }
            finally
            {
                attrs.Dispose();
                foreach (Curve c in loops.Concat(marks).Concat(engravings)) c.Dispose();
            }
        }

        internal static bool HasSection(RhinoDoc doc, RhinoObject part)
        {
            Guid previous;
            if (Guid.TryParse(part.Attributes.GetUserString("WoodNest.SectionId"), out previous) && doc.Objects.FindId(previous) != null &&
                !doc.Objects.FindId(previous).IsDeleted)
                return true;
            int group = MachiningCurves.GroupOf(doc, part);
            return group >= 0 && FlatBoards.Members(part, null).Any(o =>
                !o.IsDeleted && o.Attributes.GetUserString("WoodNest.SectionOwner") == part.Id.ToString());
        }

        private static int Layer(RhinoDoc doc, string name, Color color, List<int> newLayers)
        {
            int existing = doc.Layers.FindByFullPath(name, -1);
            if (existing < 0) return MachiningCurves.AddLayer(doc, name, color, newLayers);
            if (color == Color.Red && doc.Layers[existing].Color != color)
            {
                var layer = doc.Layers[existing];
                layer.Color = color;
                if (!doc.Layers.Modify(layer, existing, true)) throw new InvalidOperationException("无法更新内孔图层颜色。");
            }
            return existing;
        }

        private static void Add(RhinoDoc doc, Curve curve, ObjectAttributes attrs, List<Guid> ids)
        {
            Guid id = doc.Objects.AddCurve(curve, attrs);
            if (id == Guid.Empty) throw new InvalidOperationException("无法写入截面轮廓或雕刻线。");
            ids.Add(id);
        }

        private static Brep AsBrep(GeometryBase geometry)
        {
            var extrusion = geometry as Extrusion;
            if (extrusion != null) return extrusion.ToBrep();
            var surface = geometry as Surface;
            return surface == null ? null : surface.ToBrep();
        }

        private static Curve[] At(Brep brep, double z, double tolerance)
        {
            Curve[] curves;
            Point3d[] points;
            var plane = new Plane(new Point3d(0, 0, z), Vector3d.ZAxis);
            if (!plane.IsValid || !MachiningCurves.IsGeometrySafe(brep, tolerance))
                throw new InvalidOperationException("截面平面或实体无效。");
            bool success = Intersection.BrepPlane(brep, plane, tolerance, out curves, out points);
            Curve[] joined = null;
            try
            {
                if (!success || curves == null || curves.Length == 0 ||
                    curves.Any(curve => !MachiningCurves.IsGeometrySafe(curve, tolerance)))
                    throw new InvalidOperationException("板材截面无效或退化。");
                joined = Curve.JoinCurves(curves, tolerance);
                return Project(joined, tolerance);
            }
            finally
            {
                if (curves != null) foreach (Curve curve in curves) if (curve != null) curve.Dispose();
                if (joined != null) foreach (Curve curve in joined) curve.Dispose();
            }
        }

        private static Curve[] Project(Curve[] curves, double tolerance)
        {
            var loops = new List<Curve>();
            try
            {
                foreach (Curve curve in curves)
                {
                    var copy = MachiningCurves.CleanCopy(curve, tolerance, true);
                    if (copy == null) throw new InvalidOperationException("截面轮廓清洗失败。");
                    loops.Add(copy);
                    if (!copy.IsClosed) throw new InvalidOperationException("截面未形成闭合轮廓。");
                }
                var ordered = loops.OrderByDescending(c => c.GetBoundingBox(true).Diagonal.SquareLength).ToArray();
                if (ordered.Length == 0 || ordered.Skip(1).Any(hole =>
                    Curve.PlanarClosedCurveRelationship(hole, ordered[0], Plane.WorldXY, tolerance) != RegionContainment.AInsideB))
                    throw new InvalidOperationException("截面缺少唯一外轮廓或内孔超出边界。");
                for (int i = 0; i < ordered.Length; i++) MachiningCurves.Orient(ordered[i], i != 0);
                return ordered;
            }
            catch
            {
                foreach (Curve loop in loops) loop.Dispose();
                throw;
            }
        }

        private static bool HasFloors(Brep brep, Curve[] openings, double mid, bool top, double tolerance)
        {
            if (openings.Length == 0) return true;
            var unmatched = new HashSet<Curve>(openings);
            foreach (BrepFace face in brep.Faces)
            {
                Plane plane;
                if (face.Loops.Count != 1 || !face.TryGetPlane(out plane, tolerance) ||
                    Math.Abs(plane.Normal.Z) < 1 - 1e-8) continue;
                double z = face.GetBoundingBox(true).Center.Z;
                if (top ? z <= mid : z >= mid) continue;
                using (var edge = face.Loops[0].To3dCurve())
                using (var floor = MachiningCurves.CleanCopy(edge, tolerance, true))
                    if (floor != null) unmatched.RemoveWhere(opening => Same(opening, floor, tolerance));
                if (unmatched.Count == 0) return true;
            }
            return false;
        }

        internal static bool Same(Curve first, Curve second, double tolerance)
        {
            if (WoodFilletR13.InputPipeline.Duplicate(first, second, tolerance)) return true;
            var a = first.GetBoundingBox(true);
            var b = second.GetBoundingBox(true);
            if (a.Min.DistanceTo(b.Min) > tolerance || a.Max.DistanceTo(b.Max) > tolerance ||
                Math.Abs(first.GetLength() - second.GetLength()) > tolerance) return false;
            return Follows(first, second, tolerance) && Follows(second, first, tolerance);
        }

        private static bool Follows(Curve source, Curve target, double tolerance)
        {
            using (var proxy = source.ToPolyline(tolerance / 4, Math.PI / 90, 0, 0))
            {
                Polyline points;
                if (proxy == null || !proxy.TryGetPolyline(out points)) return false;
                for (int i = 1; i < points.Count; i++)
                {
                    double t;
                    Point3d middle = points[i - 1] + (points[i] - points[i - 1]) * .5;
                    if (!target.ClosestPoint(points[i], out t, tolerance) || !target.ClosestPoint(middle, out t, tolerance)) return false;
                }
                return true;
            }
        }
    }
}
