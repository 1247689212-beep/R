using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input.Custom;

[assembly: AssemblyTitle("WoodNest")]
[assembly: AssemblyDescription("木板铺平、卡口倒圆、套料与刀模节点")]
[assembly: AssemblyVersion("2.9.5.0")]
[assembly: AssemblyFileVersion("2.9.5.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
[assembly: ComVisible(false)]
[assembly: Guid("37e61e9b-1b5b-43a1-a8f3-92def72ebbd6")]

namespace WoodNest
{
    public sealed class WoodNestPlugin : Rhino.PlugIns.PlugIn
    {
        internal static WoodNestPlugin Instance { get; private set; }
        internal static PersistentSettings Preferences { get { return Instance == null ? null : Instance.Settings; } }
        public WoodNestPlugin() { Instance = this; }
        protected override void OnShutdown() { NativeWorker.StopAll(); base.OnShutdown(); }
    }

    [Guid("62fcfbc7-0f41-43b2-94cb-02cc58200c2b")]
    [CommandStyle(Style.ScriptRunner)]
    public sealed class WoodNestCommand : Command
    {
        public override string EnglishName { get { return "WoodNest"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            MachiningCurves.RequireUiThread();
            double mm = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Millimeters);
            if (doc.ModelUnitSystem == UnitSystem.None || doc.ModelUnitSystem == UnitSystem.CustomUnits ||
                !RhinoMath.IsValidDouble(mm) || mm <= 0)
            {
                RhinoApp.WriteLine("WoodNest 需要明确的模型长度单位。请先在文档属性里设置单位。");
                return Result.Failure;
            }
            using (var pick = new GetObject())
            {
                pick.SetCommandPrompt("选择铺平零件与所需孔轮廓，回车确认");
                pick.GeometryFilter = ObjectType.Curve | ObjectType.Surface | ObjectType.Brep | ObjectType.Extrusion;
                pick.EnablePreSelect(true, true);
                pick.GetMultiple(1, 0);
                if (pick.CommandResult() != Result.Success) return pick.CommandResult();
                try
                {
                    var input = new NestInput(pick.Objects().Select(o => o.Object()));
                    using (var wizard = new NestWizard(input.Geometry, mm, input))
                    {
                        bool redraw = doc.Views.RedrawEnabled;
                        doc.Views.RedrawEnabled = false;
                        try
                        {
                            bool accepted = wizard.ShowDialog(new WindowOwner(RhinoApp.MainWindowHandle())) == DialogResult.OK;
                            var issues = wizard.Rejected;
                            if (wizard.ResultLayout != null)
                            {
                                var layout = wizard.ResultLayout;
                                RhinoApp.WriteLine(string.Format("WoodNest 套料耗时：读件 {0} ms，搜索总计 {1} ms（OpenNest 进程 {2} ms，精确复核 {3} ms）。",
                                    wizard.InventoryMilliseconds, layout.SearchMilliseconds, layout.NativeMilliseconds, layout.VerificationMilliseconds));
                                foreach (Part part in wizard.ResultLayout.Unplaced)
                                    issues[part.Number] = part.SearchIssue ?? "本轮未排入木板。";
                            }
                            if (!accepted)
                            {
                                input.ShowRejected(doc, issues);
                                return Result.Cancel;
                            }
                            var writing = Stopwatch.StartNew();
                            int written = Output.WriteParts(doc, wizard.ResultLayout, mm, issues);
                            RhinoApp.WriteLine("WoodNest 写入耗时：{0} ms。", writing.ElapsedMilliseconds);
                            input.ShowRejected(doc, issues);
                            int sheets = wizard.ResultLayout.Placed.Where(p => !issues.ContainsKey(p.Part.Number))
                                .Select(p => p.Sheet).Distinct().Count();
                            RhinoApp.WriteLine("WoodNest 已生成 {0} 张板，写入 {1} 件，待查 {2} 个输入。", sheets, written, issues.Count);
                            if (written == 0) return Result.Nothing;
                        }
                        finally
                        {
                            doc.Views.RedrawEnabled = redraw;
                            if (redraw) doc.Views.Redraw();
                        }
                    }
                }
                catch (Exception ex)
                {
                    RhinoApp.WriteLine("WoodNest: " + ex.Message);
                    return Result.Failure;
                }
                finally { NativeWorker.StopAll(); }
            }
            return Result.Success;
        }

        private sealed class WindowOwner : IWin32Window
        {
            private readonly IntPtr handle;
            internal WindowOwner(IntPtr window) { handle = window; }
            public IntPtr Handle { get { return handle; } }
        }
    }

    internal static class Output
    {
        internal static void Write(RhinoDoc doc, Layout layout, double mm)
        {
            WriteParts(doc, layout, mm, null);
        }

        internal static int WriteParts(RhinoDoc doc, Layout layout, double mm, IDictionary<int, string> rejected)
        {
            NativeDwgScheme.Apply(doc);
            string batch = "WoodNest_" + DateTime.Now.ToString("yyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var added = new List<Guid>();
            var layers = new List<int>();
            var groups = new List<int>();
            int front = -1, back = -1;
            var existing = doc.Objects.BoundingBox;
            var anchor = existing.IsValid ? new Point3d(existing.Max.X + 30 / mm, existing.Min.Y, 0) : Point3d.Origin;
            var scale = Transform.Scale(Point3d.Origin, 1 / mm);
            bool redraw = doc.Views.RedrawEnabled;
            int written = 0;
            var undo = new CommandUndo(doc, "WoodNest 套料输出");
            try
            {
                doc.Views.RedrawEnabled = false;
                MachiningCurves.PrepareDrawing(doc);
                int frames = MachiningCurves.AddLayer(doc, batch + "_参考框_不切割", Color.Cyan, layers);
                int holes = MachiningCurves.AddLayer(doc, batch + "_02_内孔_先切", Color.Red, layers);
                int outlines = MachiningCurves.AddLayer(doc, batch + "_03_外轮廓_后切", Color.Black, layers);
                for (int sheet = 0; sheet < layout.Sheets; sheet++)
                {
                    var placements = layout.OnSheet(sheet);
                    int beforeSheet = written;
                    var offset = anchor + new Vector3d((layout.Width + 20) * sheet / mm, 0, 0);
                    var position = Transform.Translation(offset - Point3d.Origin) * scale;
                    Guid frameId;
                    using (var frame = new Rectangle3d(Plane.WorldXY, layout.Width, layout.Height).ToNurbsCurve())
                    {
                        if (!frame.Transform(position)) throw new InvalidOperationException("板框定位失败。");
                        frameId = Add(doc, frame, frames, sheet, null, null, null, added);
                    }
                    if (layout.Margin.HasValue) WriteBoardInfo(doc, layout, placements, offset, frames, sheet, mm, added);
                    foreach (var p in placements)
                    {
                        int first = added.Count;
                        try
                        {
                            var ids = new List<Guid>();
                            var input = p.Part.Input;
                            string key = (input == null ? null : input.Attributes.GetUserString(MachiningCurves.PartKey)) ?? Guid.NewGuid().ToString("N");
                            int inherited = input == null ? -1 : MachiningCurves.GroupOf(doc, input);
                            for (int i = 0; i < p.Part.Loops.Length; i++)
                                using (var copy = p.Part.Loops[i].DuplicateCurve())
                                {
                                    if (!copy.Transform(position * p.Transform) || !copy.Transform(Transform.PlanarProjection(Plane.WorldXY)) || !copy.IsValid || !copy.IsClosed)
                                        throw new InvalidOperationException("轮廓定位失败。");
                                    using (var simple = copy.Simplify(CurveSimplifyOptions.All, Math.Min(doc.ModelAbsoluteTolerance, 1e-7 / mm), 1e-8))
                                    {
                                        var drawing = simple != null && simple.IsValid && simple.IsClosed ? simple : copy;
                                        MachiningCurves.Orient(drawing, i != 0);
                                        ids.Add(Add(doc, drawing, i == 0 ? outlines : holes, sheet, p.Part,
                                            i == 0 ? MachiningCurves.Outer : MachiningCurves.Hole, key, added));
                                    }
                                }
                            foreach (var mark in p.Part.Marks)
                            {
                                int layer = mark.Back ? back : front;
                                if (layer < 0)
                                {
                                    layer = MachiningCurves.AddLayer(doc,
                                        batch + (mark.Back ? "_01_背面压痕" : "_01_雕刻划线_压痕"), Color.Lime, layers);
                                    if (mark.Back) back = layer;
                                    else front = layer;
                                }
                                using (var copy = mark.Curve.DuplicateCurve())
                                {
                                    if (!copy.Transform(position * p.Transform) || !copy.Transform(Transform.PlanarProjection(Plane.WorldXY)) || !copy.IsValid)
                                        throw new InvalidOperationException("压痕定位失败。");
                                    var attributes = new ObjectAttributes { LayerIndex = layer,
                                        Name = mark.Back ? "背面压痕" : "压痕", ColorSource = ObjectColorSource.ColorFromObject,
                                        ObjectColor = mark.Color };
                                    attributes.SetUserString("WoodNest.Panel", (sheet + 1).ToString());
                                    attributes.SetUserString("WoodNest.MarkSource", mark.Source.ToString());
                                    attributes.SetUserString("WoodNest.MarkOwner", ids[0].ToString());
                                    attributes.SetUserString(MachiningCurves.CutRole, MachiningCurves.Engraving);
                                    attributes.SetUserString(MachiningCurves.PartKey, key);
                                    attributes.SetUserString(MachiningCurves.Stage, MachiningCurves.Nested);
                                    attributes.SetUserString("WoodNest.Drawing", "Make2D");
                                    if (mark.Back) attributes.SetUserString("WoodNest.MarkSide", "back");
                                    var markId = doc.Objects.AddCurve(copy, attributes);
                                    if (markId == Guid.Empty) throw new InvalidOperationException("无法写入套料压痕。");
                                    added.Add(markId);
                                    ids.Add(markId);
                                }
                            }
                            if (inherited >= 0) MachiningCurves.JoinGroup(doc, inherited, ids);
                            else if (ids.Count > 1)
                            {
                                int g = doc.Groups.Add(batch + "_" + p.Part.Number, ids);
                                if (g < 0) throw new InvalidOperationException("无法将切割轮廓和压痕编组。");
                                groups.Add(g);
                            }
                            if (input != null && input.Attributes.GetUserString(MachiningCurves.Stage) == MachiningCurves.Flat)
                                using (var attrs = input.Attributes.Duplicate())
                                {
                                    attrs.SetUserString("WoodNest.NestedId", ids[0].ToString());
                                    if (!doc.Objects.ModifyAttributes(input.Id, attrs, true))
                                        throw new InvalidOperationException("无法缓存本次套料结果。");
                                }
                            written++;
                        }
                        catch (Exception ex)
                        {
                            if (rejected == null || (!(ex is InvalidOperationException) && !(ex is ArgumentException))) throw;
                            for (int i = first; i < added.Count; i++) doc.Objects.Delete(added[i], true);
                            added.RemoveRange(first, added.Count - first);
                            rejected[p.Part.Number] = ex.Message;
                        }
                    }
                    if (beforeSheet == written && doc.Objects.Delete(frameId, true)) added.Remove(frameId);
                }
            }
            catch
            {
                foreach (int group in groups) doc.Groups.Delete(group);
                foreach (Guid id in added) doc.Objects.Delete(id, true);
                foreach (int layer in layers) doc.Layers.Delete(layer, true);
                throw;
            }
            finally
            {
                try { undo.Dispose(); }
                finally
                {
                    doc.Views.RedrawEnabled = redraw;
                    if (redraw) doc.Views.Redraw();
                }
            }
            if (layout.Margin.HasValue) MachiningCurves.SelectNew(doc, added.Where(id =>
            {
                var obj = doc.Objects.FindId(id);
                return obj != null && obj.Attributes.GetUserString(MachiningCurves.Stage) == MachiningCurves.Nested &&
                    !NestInput.IsAuxiliary(obj);
            }));
            return written;
        }

        private static void WriteBoardInfo(RhinoDoc doc, Layout layout, Placement[] items, Point3d offset,
            int layer, int sheet, double mm, List<Guid> added)
        {
            using (var attrs = new ObjectAttributes { LayerIndex = layer, Name = "板材安全线" })
            {
                attrs.SetUserString("WoodNest.Reference", "1");
                attrs.SetUserString("WoodNest.Panel", (sheet + 1).ToString(CultureInfo.InvariantCulture));
                attrs.LinetypeIndex = -1; // Rhino's built-in Continuous linetype.
                attrs.LinetypeSource = ObjectLinetypeSource.LinetypeFromObject;
                double margin = layout.Margin.Value;
                var corner = offset + new Vector3d(margin / mm, margin / mm, 0);
                using (var border = new Rectangle3d(new Plane(corner, Vector3d.ZAxis),
                    (layout.Width - 2 * margin) / mm, (layout.Height - 2 * margin) / mm).ToNurbsCurve())
                    added.Add(doc.Objects.AddCurve(border, attrs));
                attrs.Name = "板材使用信息";
                double stock = items[0].Part.Stock;
                int count = layout.Placed.Where(p => p.Part.Stock == stock).Select(p => p.Sheet).Distinct().Count();
                int number = 1 + layout.Placed.Where(p => p.Part.Stock == stock && p.Sheet < sheet).Select(p => p.Sheet).Distinct().Count();
                double utilization = items.Sum(p => p.Part.Area) / (layout.Width * layout.Height);
                string label = string.Format(CultureInfo.InvariantCulture, "板厚: {0} | 第 {1}/{2} 板 | 零件数: {3} | 利用率: {4:0.0%}",
                    stock > 0 ? stock.ToString("0.0##", CultureInfo.InvariantCulture) + " mm" : "未知", number, count, items.Length, utilization);
                added.Add(doc.Objects.AddText(label, new Plane(offset + new Vector3d(0, (layout.Height + 5) / mm, 0),
                    Vector3d.ZAxis), 4 / mm, "Microsoft YaHei", false, false, TextJustification.BottomLeft, attrs));
            }
        }

        private static Guid Add(RhinoDoc doc, Curve curve, int layer, int sheet, Part part,
            string role, string key, List<Guid> added)
        {
            var attr = new ObjectAttributes { LayerIndex = layer, Name = part == null ? "板 " + (sheet + 1) : "零件 " + part.Number };
            attr.SetUserString("WoodNest.Panel", (sheet + 1).ToString());
            if (part == null) attr.SetUserString("WoodNest.Reference", "1");
            if (part == null) { attr.LinetypeIndex = -1; attr.LinetypeSource = ObjectLinetypeSource.LinetypeFromObject; }
            if (part != null)
            {
                attr.SetUserString("WoodNest.Part", part.Number.ToString());
                attr.SetUserString("WoodNest.Type", part.Type.ToString());
                attr.SetUserString(MachiningCurves.CutRole, role);
                attr.SetUserString(MachiningCurves.PartKey, key);
                attr.SetUserString(MachiningCurves.Stage, MachiningCurves.Nested);
                attr.SetUserString("WoodNest.Drawing", "Make2D");
                attr.SetUserString("WoodNest.ThicknessMm", part.Stock.ToString("0.###", CultureInfo.InvariantCulture));
                if (part.Input != null)
                    attr.SetUserString(MachiningCurves.Source, part.Input.Attributes.GetUserString(MachiningCurves.Source) ?? part.Input.Id.ToString());
            }
            Guid id = doc.Objects.AddCurve(curve, attr);
            if (id == Guid.Empty) throw new InvalidOperationException("无法写入套料轮廓。");
            added.Add(id);
            return id;
        }
    }

    internal static class RejectedParts
    {
        internal static void Show(RhinoDoc doc, IEnumerable<RhinoObject> objects)
        {
            var outlines = new List<Curve[]>();
            try
            {
                foreach (var obj in objects.Where(o => o != null).GroupBy(o => o.Id).Select(g => g.First()))
                {
                    try
                    {
                        var geometry = obj.Geometry;
                        if (geometry == null) continue;
                        var curve = geometry as Curve;
                        if (curve != null && curve.IsValid)
                        {
                            outlines.Add(new[] { curve.DuplicateCurve() });
                            continue;
                        }
                        var box = geometry.GetBoundingBox(false);
                        if (!box.IsValid) continue;
                        if (box.Diagonal.SquareLength < 1e-12)
                            box.Inflate(.5 * RhinoMath.UnitScale(UnitSystem.Millimeters, doc.ModelUnitSystem));
                        outlines.Add(box.GetEdges().Where(edge => edge.IsValid)
                            .Select(edge => (Curve)new LineCurve(edge)).ToArray());
                    }
                    catch (Exception ex)
                    {
                        if (!(ex is InvalidOperationException) && !(ex is ArgumentException)) throw;
                        RhinoApp.WriteLine("无法定位待查对象 {0}。", obj.Id);
                    }
                }
                WoodDieNode.UncutHighlight.ShowRejected(doc, outlines.Where(group => group.Length != 0).ToList());
            }
            finally { foreach (var curve in outlines.SelectMany(group => group)) curve.Dispose(); }
        }
    }
}
