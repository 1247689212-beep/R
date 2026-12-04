using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using System.Linq;
using System.Threading.Tasks;

namespace WoodNest
{
    internal sealed class CommandUndo : IDisposable
    {
        private readonly RhinoDoc doc;
        private readonly uint serial;

        internal CommandUndo(RhinoDoc doc, string name)
        {
            MachiningCurves.RequireUiThread();
            this.doc = doc;
            if (!doc.UndoRecordingIsActive) serial = doc.BeginUndoRecord(name);
        }

        public void Dispose()
        {
            if (serial != 0) doc.EndUndoRecord(serial);
        }
    }

    internal static class MachiningCurves
    {
        internal const string CutRole = "WoodNest.CutRole";
        internal const string PartKey = "WoodNest.PartKey";
        internal const string FlatLink = "WoodNest.FlatLink";
        internal const string Outer = "outer", Hole = "hole", Engraving = "engraving";
        internal const string Stage = "WoodNest.Stage", Source = "WoodNest.Source";
        internal const string Flat = "flat", Nested = "nested", Cut = "cut";

        internal static bool IsAutoNumber(RhinoObject obj)
        {
            return obj.Attributes.GetUserString(CutRole) == Engraving &&
                obj.Attributes.GetUserString(PartNumbers.Number) != null;
        }

        internal static void PrepareDrawing(RhinoDoc doc)
        {
            RequireUiThread();
            int removed = 0, recolored = 0, dots = 0;
            var filter = new ObjectEnumeratorSettings { ActiveObjects = true, NormalObjects = true,
                LockedObjects = false, HiddenObjects = false, IdefObjects = false, ObjectTypeFilter = ObjectType.Curve | ObjectType.TextDot };
            foreach (var obj in doc.Objects.GetObjectList(filter).ToArray())
            {
                bool editable = !obj.IsLocked && !obj.IsReference;
                for (var layer = doc.Layers[obj.Attributes.LayerIndex]; layer != null; layer = doc.Layers.FindId(layer.ParentLayerId))
                {
                    if (!layer.IsVisible || layer.IsLocked) editable = false;
                    if (layer.ParentLayerId == Guid.Empty) break;
                }
                if (!editable) continue;
                string role = obj.Attributes.GetUserString(CutRole);
                if (obj.ObjectType == ObjectType.TextDot)
                {
                    if (obj.Attributes.GetUserString("WF.Diagnostic") == "1")
                    {
                        if (!doc.Objects.Delete(obj, true)) throw new InvalidOperationException("无法删除旧倒角诊断文字点。");
                        dots++;
                    }
                }
                else if (IsAutoNumber(obj))
                {
                    if (!doc.Objects.Delete(obj, true)) throw new InvalidOperationException("无法删除旧自动编号。");
                    removed++;
                }
                else if (role == Hole && obj.Attributes.DrawColor(doc).ToArgb() != Color.Red.ToArgb())
                    using (var attributes = obj.Attributes.Duplicate())
                    {
                        attributes.ColorSource = ObjectColorSource.ColorFromObject;
                        attributes.ObjectColor = Color.Red;
                        if (!doc.Objects.ModifyAttributes(obj, attributes, true))
                            throw new InvalidOperationException("无法将内孔改为红色。");
                        recolored++;
                    }
            }
            if (removed > 0 || recolored > 0 || dots > 0)
                RhinoApp.WriteLine("已删除自动编号线 {0} 条、旧诊断文字点 {1} 个，内孔改红 {2} 条。", removed, dots, recolored);
        }

        internal static void RequireUiThread()
        {
            if (RhinoApp.InvokeRequired) throw new InvalidOperationException("Rhino 几何或文档操作必须在主线程执行。");
        }

        internal static T OnUiThread<T>(Func<T> work)
        {
            if (!RhinoApp.InvokeRequired) return work();
            var completion = new TaskCompletionSource<T>();
            RhinoApp.InvokeOnUiThread(new Action(() =>
            {
                try { completion.SetResult(work()); }
                catch (Exception error) { completion.SetException(error); }
            }));
            return completion.Task.GetAwaiter().GetResult();
        }

        internal static bool IsGeometrySafe(GeometryBase geometry, double tolerance, bool requireArea = false)
        {
            if (geometry == null || !RhinoMath.IsValidDouble(tolerance) || tolerance <= 0 || !geometry.IsValid) return false;
            var bounds = geometry.GetBoundingBox(true);
            if (!bounds.IsValid || !RhinoMath.IsValidDouble(bounds.Diagonal.Length) || bounds.Diagonal.Length <= tolerance) return false;
            var curve = geometry as Curve;
            if (curve != null)
            {
                double length = curve.GetLength();
                if (!curve.PointAtStart.IsValid || !curve.PointAtEnd.IsValid ||
                    !RhinoMath.IsValidDouble(length) || length <= tolerance) return false;
            }
            if (!requireArea) return true;
            var brep = geometry as Brep;
            var surface = geometry as Surface;
            var extrusion = geometry as Extrusion;
            using (var copy = extrusion == null ? null : extrusion.ToBrep())
            using (var area = curve != null ? AreaMassProperties.Compute(curve) : brep != null ? AreaMassProperties.Compute(brep) :
                surface != null ? AreaMassProperties.Compute(surface) : copy == null ? null : AreaMassProperties.Compute(copy))
                return area != null && RhinoMath.IsValidDouble(area.Area) && Math.Abs(area.Area) > tolerance * tolerance;
        }

        internal static int GroupOf(RhinoDoc doc, RhinoObject obj)
        {
            var groups = obj.Attributes.GetGroupList() ?? new int[0];
            string name = obj.Attributes.GetUserString("WoodNest.GroupName");
            int index;
            if (name != null)
            {
                if (int.TryParse(obj.Attributes.GetUserString("GroupIndex"), out index) && groups.Contains(index) &&
                    !doc.Groups.IsDeleted(index) && doc.Groups.GroupName(index) == name) return index;
                index = doc.Groups.Find(name);
                return groups.Contains(index) ? index : -1;
            }
            foreach (int group in groups)
                if (!doc.Groups.IsDeleted(group) && IsPartGroup(doc.Groups.GroupName(group))) return group;
            return -1;
        }

        internal static bool IsPartGroup(string name)
        {
            return name != null && name.StartsWith("WoodNestFlattenLink_", StringComparison.Ordinal);
        }

        internal static void SetGroup(RhinoDoc doc, ObjectAttributes attr, int group)
        {
            attr.SetUserString("GroupIndex", group.ToString(CultureInfo.InvariantCulture));
            attr.SetUserString("WoodNest.GroupName", doc.Groups.GroupName(group));
        }

        internal static void JoinGroup(RhinoDoc doc, int group, IEnumerable<Guid> ids)
        {
            RequireUiThread();
            if (group < 0) return;
            foreach (Guid id in ids)
            {
                var obj = doc.Objects.FindId(id);
                if (obj == null) throw new InvalidOperationException("找不到新生成的组成员。");
                using (var attrs = obj.Attributes.Duplicate())
                {
                    SetGroup(doc, attrs, group);
                    if (!doc.Objects.ModifyAttributes(id, attrs, true) ||
                        (!(attrs.GetGroupList() ?? new int[0]).Contains(group) && !doc.Groups.AddToGroup(group, id)))
                        throw new InvalidOperationException("无法继承来源零件的组。");
                }
            }
        }

        internal static void SelectNew(RhinoDoc doc, IEnumerable<Guid> items)
        {
            RequireUiThread();
            var ids = items.ToArray();
            if (ids.Length == 0) return;
            doc.Objects.UnselectAll();
            foreach (Guid id in ids)
            {
                var obj = doc.Objects.FindId(id);
                if (obj != null) obj.Select(true, true, true, false, false, false);
            }
        }

        internal static void SaveTransform(ObjectAttributes attr, Transform? value)
        {
            attr.SetUserString("WoodNest.ToOriginal", value.HasValue ? string.Join(",", Enumerable.Range(0, 16)
                .Select(i => value.Value[i / 4, i % 4].ToString("R", CultureInfo.InvariantCulture))) : null);
        }

        internal static Transform? OriginalTransform(ObjectAttributes attr)
        {
            string value = attr.GetUserString("WoodNest.ToOriginal");
            if (value == null) return null;
            string[] cells = value.Split(',');
            if (cells.Length != 16) return null;
            var transform = Transform.Identity;
            for (int i = 0; i < 16; i++)
            {
                double number;
                if (!double.TryParse(cells[i], NumberStyles.Float, CultureInfo.InvariantCulture, out number) ||
                    !RhinoMath.IsValidDouble(number)) return null;
                transform[i / 4, i % 4] = number;
            }
            return transform.IsValid ? transform : (Transform?)null;
        }

        internal static void Orient(Curve curve, bool hole)
        {
            if (!curve.IsClosed) return;
            CurveOrientation direction = curve.ClosedCurveOrientation(Plane.WorldXY);
            if ((hole && direction == CurveOrientation.CounterClockwise) ||
                (!hole && direction == CurveOrientation.Clockwise))
                curve.Reverse();
        }

        internal static bool InsideOddNumber(Curve curve, IDictionary<Curve, BoundingBox> possibleOutlines, double tolerance)
        {
            var bounds = curve.GetBoundingBox(true);
            double area = bounds.Diagonal.X * bounds.Diagonal.Y;
            return possibleOutlines.Count(entry =>
            {
                if (ReferenceEquals(curve, entry.Key)) return false;
                var box = entry.Value;
                if (box.Diagonal.X * box.Diagonal.Y <= area + tolerance * tolerance || !box.Contains(bounds)) return false;
                return Curve.PlanarClosedCurveRelationship(curve, entry.Key, Plane.WorldXY, tolerance) == RegionContainment.AInsideB;
            }) % 2 != 0;
        }

        internal static Curve CleanCopy(Curve source, double tolerance, bool close)
        {
            var copy = source.DuplicateCurve();
            if (copy == null) return null;
            try
            {
                if (!copy.Transform(Transform.PlanarProjection(Plane.WorldXY))) return null;
                var cleaned = copy.DuplicateCurve();
                if (cleaned != null)
                {
                    cleaned.RemoveShortSegments(tolerance);
                    if (cleaned.IsValid && cleaned.IsClosed == copy.IsClosed)
                    {
                        copy.Dispose();
                        copy = cleaned;
                    }
                    else cleaned.Dispose();
                }
                var simplified = copy.Simplify(CurveSimplifyOptions.All, tolerance, Math.PI / 1800);
                if (simplified != null)
                {
                    if (simplified.IsValid && simplified.IsClosed == copy.IsClosed)
                    {
                        copy.Dispose();
                        copy = simplified;
                    }
                    else simplified.Dispose();
                }
                if (close && !copy.IsClosed && !copy.IsLinear(tolerance) &&
                    copy.PointAtStart.DistanceTo(copy.PointAtEnd) <= tolerance)
                {
                    var closed = copy.DuplicateCurve();
                    if (closed != null && closed.MakeClosed(tolerance) && closed.IsValid && closed.IsClosed)
                    {
                        copy.Dispose();
                        copy = closed;
                    }
                    else if (closed != null) closed.Dispose();
                }
                if (!copy.IsValid) return null;
                var result = copy;
                copy = null;
                return result;
            }
            finally { if (copy != null) copy.Dispose(); }
        }

        internal static int AddLayer(RhinoDoc doc, string name, Color color, List<int> layers)
        {
            RequireUiThread();
            int layer = doc.Layers.Add(new Layer { Name = name, Color = color });
            if (layer < 0) throw new InvalidOperationException("无法创建加工图层。");
            layers.Add(layer);
            return layer;
        }
    }
}
