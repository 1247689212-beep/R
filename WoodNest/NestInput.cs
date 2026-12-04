using System;
using System.Collections.Generic;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace WoodNest
{
    internal sealed class NestInput
    {
        private readonly RhinoObject[] owners;
        private readonly RhinoObject[] marks;
        private readonly string[] partKeys, cutRoles;
        internal readonly GeometryBase[] Geometry;
        internal readonly int Selected;

        internal NestInput(IEnumerable<RhinoObject> selection)
        {
            var picked = selection.Where(o => o != null).GroupBy(o => o.Id).Select(g => g.First()).ToArray();
            Selected = picked.Length;
            var linkedSources = new HashSet<Guid>();
            foreach (var obj in picked)
            {
                Guid source;
                if ((obj.Attributes.GetUserString(MachiningCurves.FlatLink) != null ||
                    obj.Attributes.GetUserString(MachiningCurves.Stage) == MachiningCurves.Nested) &&
                    Guid.TryParse(obj.Attributes.GetUserString("WoodNest.Source"), out source)) linkedSources.Add(source);
            }
            owners = picked.Where(o => !linkedSources.Contains(o.Id) && !IsAuxiliary(o) && CanNest(o)).ToArray();
            Geometry = owners.Select(o => o.Geometry).ToArray();
            partKeys = owners.Select(o => o.Attributes.GetUserString(MachiningCurves.PartKey)).ToArray();
            cutRoles = owners.Select(o => o.Attributes.GetUserString(MachiningCurves.CutRole)).ToArray();
            marks = picked.Concat(owners.SelectMany(o => FlatBoards.Members(o, null))).Where(o => IsMark(o) && !MachiningCurves.IsAutoNumber(o))
                .GroupBy(o => o.Id).Select(g => g.First()).ToArray();
        }

        private static bool CanNest(RhinoObject obj)
        {
            string stage = obj.Attributes.GetUserString(MachiningCurves.Stage);
            Guid output;
            return stage != MachiningCurves.Nested && stage != MachiningCurves.Cut &&
                (!Guid.TryParse(obj.Attributes.GetUserString("WoodNest.NestedId"), out output) ||
                 obj.Document.Objects.FindId(output) == null || obj.Document.Objects.FindId(output).IsDeleted);
        }

        internal Part[] Read(GeometryBase[] geometry, double mm, bool infer, IDictionary<int, string> rejected)
        {
            return Inventory.ReadLinked(geometry, mm, infer, rejected, partKeys, cutRoles);
        }

        internal static bool IsAuxiliary(RhinoObject obj)
        {
            return IsMark(obj) || IsGuide(obj);
        }

        private static bool IsMark(RhinoObject obj)
        {
            if (!(obj.Geometry is Curve)) return false;
            var attr = obj.Attributes;
            var layer = obj.Document.Layers[attr.LayerIndex];
            return attr.GetUserString(MachiningCurves.CutRole) == MachiningCurves.Engraving ||
                !string.IsNullOrEmpty(attr.GetUserString("WoodNest.MarkSource")) ||
                !string.IsNullOrEmpty(attr.GetUserString("WoodNest.MarkOwner")) ||
                (layer != null && (layer.Name == "压痕" ||
                    (layer.Name.StartsWith("WoodNest_", StringComparison.Ordinal) &&
                    (layer.Name.EndsWith("_压痕", StringComparison.Ordinal) || layer.Name.EndsWith("_背面压痕", StringComparison.Ordinal)))));
        }

        private static bool IsGuide(RhinoObject obj)
        {
            var attr = obj.Attributes;
            if (attr.GetUserString("WoodNest.Reference") == "1") return true;
            var layer = obj.Document.Layers[attr.LayerIndex];
            return layer != null && layer.Name.StartsWith("WoodNest", StringComparison.Ordinal) &&
                (layer.Name.EndsWith("_板框", StringComparison.Ordinal) ||
                 layer.Name.EndsWith("_板框与标注", StringComparison.Ordinal)) &&
                !string.IsNullOrEmpty(attr.GetUserString("WoodNest.Panel"));
        }

        internal int Attach(Part[] parts, double mm)
        {
            foreach (var part in parts)
            {
                part.Input = owners[part.Number - 1];
                if (!(part.Input.Geometry is Curve))
                {
                    double height = part.Input.Geometry.GetBoundingBox(true).Diagonal.Z * mm;
                    part.Stock = FlatBoards.StockThickness(height, 0);
                    if (part.Stock == 0 && height > Part.Tolerance) part.Stock = Math.Round(height, 3);
                }
            }
            var indexed = parts.ToDictionary(p => owners[p.Number - 1].Id);
            var bounds = indexed.Values.ToDictionary(p => p.Number, p => Geometry[p.Number - 1].GetBoundingBox(true));
            var scale = Transform.Scale(Point3d.Origin, mm);
            int skipped = 0;
            foreach (var source in marks)
            {
                Curve copy = null;
                try
                {
                    var curve = (Curve)source.Geometry;
                    var box = curve.GetBoundingBox(true);
                    Guid ownerId;
                    Part owner;
                    bool back;
                    bool tagged = Guid.TryParse(source.Attributes.GetUserString("WoodNest.MarkOwner"), out ownerId);
                    if (tagged) ownerId = FollowFilletResult(source, ownerId);
                    if (tagged && indexed.TryGetValue(ownerId, out owner))
                    {
                        if (!Fits(box, bounds[owner.Number], mm, out back))
                        {
                            skipped++;
                            continue;
                        }
                    }
                    else
                    {
                        var members = FlatBoards.Members(source, null);
                        if (tagged && members.Any(o => o.Id == ownerId))
                        {
                            skipped++;
                            continue;
                        }
                        var related = members.Select(o => o.Id).Distinct()
                            .Where(indexed.ContainsKey).Select(id => indexed[id])
                            .Where(p => { bool side; return Fits(box, bounds[p.Number], mm, out side); })
                            .Take(2).ToArray();
                        if (related.Length != 1)
                        {
                            skipped++;
                            continue;
                        }
                        owner = related[0];
                        Fits(box, bounds[owner.Number], mm, out back);
                    }
                    copy = curve.DuplicateCurve();
                    var normalize = Transform.Translation(-owner.Origin.X, -owner.Origin.Y, 0) * scale;
                    if (copy == null || !copy.Transform(normalize * Transform.PlanarProjection(Plane.WorldXY)) || !copy.IsValid)
                    {
                        skipped++;
                        continue;
                    }
                    bool backside = back || source.Attributes.GetUserString("WoodNest.MarkSide") == "back";
                    var color = source.Attributes.DrawColor(source.Document);
                    if (owner.Marks.Any(mark => mark.Back == backside && mark.Color.ToArgb() == color.ToArgb() &&
                        WoodFilletR13.InputPipeline.Duplicate(mark.Curve, copy, 1e-7))) continue;
                    Polyline polyline;
                    Point3d[] points = null;
                    if (copy.TryGetPolyline(out polyline)) points = polyline.ToArray();
                    else using (var poly = copy.ToPolyline(Part.Chord, Math.PI / 36, 0, 0))
                        if (poly != null && poly.TryGetPolyline(out polyline)) points = polyline.ToArray();
                    owner.Marks.Add(new BoardMark { Curve = copy, Color = color,
                        Source = source.Id, Back = backside,
                        Preview = points });
                    copy = null;
                }
                catch (Exception ex)
                {
                    if (!(ex is InvalidOperationException) && !(ex is ArgumentException)) throw;
                    skipped++;
                }
                finally { if (copy != null) copy.Dispose(); }
            }
            return skipped;
        }

        internal void ShowRejected(RhinoDoc doc, IDictionary<int, string> issues)
        {
            foreach (var issue in issues.OrderBy(item => item.Key))
                RhinoApp.WriteLine("WoodNest 对象 {0} [{1}]。{2}", issue.Key, owners[issue.Key - 1].Id, issue.Value);
            RejectedParts.Show(doc, issues.Keys.Select(i => owners[i - 1]));
        }

        private static Guid FollowFilletResult(RhinoObject source, Guid id)
        {
            var seen = new HashSet<Guid>();
            while (seen.Add(id))
            {
                var contour = source.Document.Objects.FindId(id);
                Guid next;
                if (contour == null || string.IsNullOrEmpty(contour.Attributes.GetUserString("WF.OriginalLayer")) ||
                    !Guid.TryParse(contour.Attributes.GetUserString("WF.ResultId"), out next) ||
                    source.Document.Objects.FindId(next) == null || seen.Contains(next))
                    break;
                id = next;
            }
            return id;
        }

        private static bool Fits(BoundingBox curve, BoundingBox owner, double mm, out bool back)
        {
            double tol = Part.Tolerance / mm;
            bool top = Math.Abs(curve.Min.Z - owner.Max.Z) <= tol && Math.Abs(curve.Max.Z - owner.Max.Z) <= tol;
            bool bottom = Math.Abs(curve.Min.Z - owner.Min.Z) <= tol && Math.Abs(curve.Max.Z - owner.Min.Z) <= tol;
            back = bottom && !top;
            return curve.IsValid && owner.IsValid && (top || bottom) &&
                curve.Min.X >= owner.Min.X - tol && curve.Max.X <= owner.Max.X + tol &&
                curve.Min.Y >= owner.Min.Y - tol && curve.Max.Y <= owner.Max.Y + tol;
        }
    }
}
