using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input.Custom;

namespace WoodNest
{
    [Guid("31ab3c7a-fbaa-45ae-b06a-af14d6ed1f8f")]
    [CommandStyle(Style.ScriptRunner)]
    public sealed class WoodNestExportLaserCommand : Command
    {
        public override string EnglishName { get { return "WoodNestExportLaserDWG"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            using (var pick = new GetObject())
            {
                pick.SetCommandPrompt("选择打节点后的激光刀线及所需雕刻线，保留断口；回车导出DWG2004");
                pick.GeometryFilter = ObjectType.Curve; pick.SubObjectSelect = false;
                pick.GetMultiple(1, 0);
                if (pick.CommandResult() != Result.Success) return pick.CommandResult();
                using (var dialog = new SaveFileDialog { Title = "导出激光DWG2004（纯二维线弧）", Filter = "DWG (*.dwg)|*.dwg", DefaultExt = "dwg", AddExtension = true, FileName = "Laser-2004.dwg" })
                {
                    if (dialog.ShowDialog(new WindowOwner()) != DialogResult.OK) return Result.Cancel;
                    try
                    {
                        int count = LaserExport.Write(doc, pick.Objects().Select(x => x.Object()).ToArray(), dialog.FileName);
                        RhinoApp.WriteLine("已导出{0}条二维直线/圆弧/圆，DWG2004：{1}", count, dialog.FileName);
                        return Result.Success;
                    }
                    catch (Exception e) { RhinoApp.WriteLine("激光导出失败：" + e.Message); return Result.Failure; }
                }
            }
        }
        private sealed class WindowOwner : IWin32Window { public IntPtr Handle { get { return RhinoApp.MainWindowHandle(); } } }
    }

    internal static class LaserExport
    {
        internal static int Write(RhinoDoc doc, IList<RhinoObject> sources, string path)
        {
            double removedLength;
            return Write(doc, sources, path, out removedLength);
        }

        internal static int Write(RhinoDoc doc, IList<RhinoObject> sources, string path, out double removedLength)
        {
            removedLength = 0;
            MachiningCurves.RequireUiThread();
            if (RhinoDoc.ActiveDoc == null || RhinoDoc.ActiveDoc.RuntimeSerialNumber != doc.RuntimeSerialNumber)
                throw new InvalidOperationException("请在当前Rhino图纸中导出。");
            if (doc.ModelUnitSystem != UnitSystem.Millimeters)
                throw new InvalidOperationException("激光DWG使用毫米图纸；请先用Rhino单位转换并缩放为毫米。");
            path = Path.GetFullPath(path);
            string job = Guid.NewGuid().ToString("N"), stage = Path.Combine(Path.GetDirectoryName(path), ".laser-" + job + ".dwg");
            string ini = Path.Combine(Path.GetTempPath(), "WoodNest-Laser-" + job + ".ini");
            var selection = doc.Objects.GetSelectedObjects(false, false).Select(x => x.Id).ToArray();
            var copies = new List<Guid>(); var layers = new List<int>(); var layerMap = new Dictionary<int, int>();
            var buckets = new Dictionary<string, List<Curve>>(); var owned = new List<Curve>();
            bool redraw = doc.Views.RedrawEnabled, undo = doc.UndoRecordingEnabled, modified = doc.Modified;
            int removed = 0, duplicates = 0, excluded = 0;
            try
            {
                using (var preset = typeof(LaserExport).Assembly.GetManifestResourceStream("WoodNest.Laser2004.ini"))
                using (var file = File.Create(ini))
                {
                    if (preset == null) throw new InvalidDataException("缺少DWG2004配置。");
                    preset.CopyTo(file);
                }
                doc.Views.RedrawEnabled = false; doc.UndoRecordingEnabled = false; doc.Objects.UnselectAll();
                foreach (var source in sources)
                {
                    if (source == null) continue;
                    var curve = source.Geometry as Curve;
                    if (source.IsHidden || source.Attributes.GetUserString("WF.Diagnostic") == "1" || source.Attributes.GetUserString("WoodNest.Reference") == "1")
                    {
                        excluded++; if (curve != null) removedLength += curve.GetLength(); continue;
                    }
                    if (curve == null) throw new InvalidDataException("只导出独立加工曲线；图块请先在副本中炸开。");
                    List<Curve> pieces;
                    try { pieces = LaserCurves.Prepare(curve, doc.ModelAbsoluteTolerance, 1); }
                    catch (Exception e) { throw new InvalidDataException("对象" + source.Id + "：" + e.Message, e); }
                    owned.AddRange(pieces); if (pieces.Count == 0) { removed++; removedLength += curve.GetLength(); continue; }
                    int sourceLayer = source.Attributes.LayerIndex, layer;
                    if (!layerMap.TryGetValue(sourceLayer, out layer))
                    {
                        layer = doc.Layers.Add("LASER_" + sourceLayer + "_" + job.Substring(0, 8), doc.Layers[sourceLayer].Color);
                        if (layer < 0) throw new IOException("无法创建临时导出层。");
                        layers.Add(layer); layerMap.Add(sourceLayer, layer);
                    }
                    var color = source.Attributes.DrawColor(doc);
                    using (var attrs = new ObjectAttributes { LayerIndex = layer, ColorSource = ObjectColorSource.ColorFromObject, ObjectColor = color,
                        LinetypeSource = ObjectLinetypeSource.LinetypeFromObject, LinetypeIndex = -1 })
                    foreach (var piece in pieces)
                    {
                        var b = piece.GetBoundingBox(true);
                        string key = sourceLayer + ":" + color.ToArgb() + ":" + string.Join(",", new[] { b.Min.X, b.Min.Y, b.Max.X, b.Max.Y }.Select(x => x.ToString("F6", CultureInfo.InvariantCulture)));
                        List<Curve> prior;
                        if (!buckets.TryGetValue(key, out prior)) { prior = new List<Curve>(); buckets.Add(key, prior); }
                        if (prior.Any(x => LaserCurves.Duplicate(x, piece, 1e-9))) { duplicates++; removedLength += piece.GetLength(); continue; }
                        prior.Add(piece);
                        Guid id = doc.Objects.AddCurve(piece, attrs);
                        if (id == Guid.Empty) throw new IOException("无法写入临时线弧。");
                        copies.Add(id);
                        if (doc.Objects.FindId(id).Select(true, true, true, false, false, false) == 0)
                            throw new IOException("无法选中临时线弧。");
                    }
                }
                if (copies.Count == 0) throw new InvalidDataException("没有达到0.001mm最小长度的加工线。");
                if (!RhinoApp.RunScript(string.Format("_-Export \"{0}\" _FromIni \"{1}\" _Enter", stage, ini), false) || !File.Exists(stage))
                    throw new IOException("Rhino未完成DWG写入。");
                using (var reader = new BinaryReader(File.OpenRead(stage)))
                    if (new string(reader.ReadChars(6)) != "AC1018") throw new InvalidDataException("输出不是DWG2004，拒绝交付。");
                if (File.Exists(path)) File.Replace(stage, path, null); else File.Move(stage, path);
                RhinoApp.WriteLine(string.Format(CultureInfo.InvariantCulture, "导出副本：过滤隐藏/参考/诊断对象{0}，小于0.001mm对象{1}，同层同色完全重线{2}；未输出刀线总长{3:G12}mm，未跨节点断口Join。", excluded, removed, duplicates, removedLength));
                return copies.Count;
            }
            finally
            {
                try
                {
                    foreach (Guid id in copies) { var obj = doc.Objects.FindId(id); if (obj != null && !doc.Objects.Purge(obj)) doc.Objects.Delete(id, true); }
                    foreach (int layer in layers) doc.Layers.Purge(layer, true);
                    doc.Objects.UnselectAll(); foreach (Guid id in selection)
                    {
                        var obj = doc.Objects.FindId(id); if (obj != null) obj.Select(true, true, true, false, false, false);
                    }
                    doc.Modified = modified;
                }
                finally
                {
                    foreach (var curve in owned) curve.Dispose();
                    doc.UndoRecordingEnabled = undo; doc.Views.RedrawEnabled = redraw;
                    if (redraw) doc.Views.Redraw();
                    File.Delete(stage); File.Delete(ini);
                }
            }
        }
    }
}
