using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
using Rhino.UI;

#if !WOODNEST_SUITE
[assembly: Guid("c0bc4af4-4897-4129-a6b7-b6fce027675b")]
[assembly: ComVisible(false)]
[assembly: AssemblyTitle("WoodDieNode")]
[assembly: AssemblyProduct("WoodDieNode")]
[assembly: AssemblyDescription("木制刀模打节点")]
[assembly: AssemblyVersion("1.10.0.0")]
[assembly: AssemblyFileVersion("1.10.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
#endif

namespace WoodDieNode
{
#if !WOODNEST_SUITE
    public sealed class WoodDieNodePlugin : Rhino.PlugIns.PlugIn
    {
    }
#endif

    [Guid("3f8a812e-dcfc-4d53-8580-f3fba01ef785")]
    [CommandStyle(Style.ScriptRunner)]
    public sealed class WoodDieNodeCommand : Command
    {
        public override string EnglishName { get { return "WoodDieNode"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (doc.ModelUnitSystem == UnitSystem.None || doc.ModelUnitSystem == UnitSystem.CustomUnits)
            {
                RhinoApp.WriteLine("请先将模型设为有实际尺寸的单位，例如毫米。");
                return Result.Failure;
            }
            double mm = RhinoMath.UnitScale(UnitSystem.Millimeters, doc.ModelUnitSystem);
            if (!(mm > 0) || double.IsInfinity(mm)) return Result.Failure;

            double width;
            bool reinforced, greenEngraving;
#if WOODNEST_SUITE
            var preferences = WoodNest.WoodNestPlugin.Preferences;
            bool previousMdf = preferences != null && preferences.GetBool("NodeMDF", false);
            double custom = preferences == null ? 0 : preferences.GetDouble("NodeWidth295", 0);
#else
            bool previousMdf = false;
            double custom = 0;
#endif
            using (var material = new GetOption())
            using (var widthOption = new OptionDouble(custom, 0, 1))
            using (var reinforcement = new OptionToggle(false, "Off", "On"))
            using (var greenLines = new OptionToggle(false, new LocalizeStringPair("Avoid", "避让"),
                new LocalizeStringPair("Engrave", "刻线")))
            {
                material.SetCommandPrompt("选择材料或回车沿用上次设置。节点宽度为 0 时使用材料默认值");
                material.AcceptNothing(true);
                int wood = material.AddOption(new LocalizeStringPair("Wood", "木板"));
                int mdf = material.AddOption(new LocalizeStringPair("MDF", "密度板"));
                if (wood == 0) wood = material.AddOption("Wood");
                if (mdf == 0) mdf = material.AddOption("MDF");
                var toggle = reinforcement;
                int reinforce = material.AddOptionToggle(new LocalizeStringPair("ReinforceWood", "大木板加固"), ref toggle);
                var greenToggle = greenLines;
                int green = material.AddOptionToggle(new LocalizeStringPair("GreenLines", "绿线用途"), ref greenToggle);
                if (green == 0) green = material.AddOptionToggle("GreenLines", ref greenToggle);
                var customOption = widthOption;
                int widthIndex = material.AddOptionDouble(new LocalizeStringPair("NodeWidth", "节点宽度"), ref customOption);
                GetResult choice;
                do { choice = material.Get(); }
                while (choice == GetResult.Option && ((reinforce > 0 && material.OptionIndex() == reinforce) ||
                    (green > 0 && material.OptionIndex() == green) || material.OptionIndex() == widthIndex));
                if (choice != GetResult.Option && choice != GetResult.Nothing) return material.CommandResult();
                bool useMdf = choice == GetResult.Nothing ? previousMdf : material.OptionIndex() == mdf;
                if (choice == GetResult.Option && material.OptionIndex() != wood && material.OptionIndex() != mdf) return Result.Cancel;
                custom = customOption.CurrentValue;
                if (custom > 0 && custom < .1) { RhinoApp.WriteLine("节点宽度请输入 0 或 0.10–1.00 mm。"); return Result.Cancel; }
#if WOODNEST_SUITE
                width = custom > 0 ? custom : useMdf ? 0.40 : 0.35;
                if (preferences != null) { preferences.SetDouble("NodeWidth295", custom); preferences.SetBool("NodeMDF", useMdf); }
#else
                width = custom > 0 ? custom : useMdf ? 0.45 : 0.30;
#endif
                reinforced = width == 0.30 && toggle.CurrentValue;
                greenEngraving = greenToggle.CurrentValue;
            }

            var selected = new HashSet<Guid>();
            using (var objects = new GetObject())
            {
                objects.SetCommandPrompt("选择待处理的刀线或块，按回车进入预览");
                objects.GeometryFilter = ObjectType.Curve | ObjectType.InstanceReference;
                objects.SubObjectSelect = false;
                objects.EnablePreSelect(true, true);
                objects.GetMultiple(1, 0);
                if (objects.CommandResult() != Result.Success) return objects.CommandResult();
                for (int i = 0; i < objects.ObjectCount; i++) selected.Add(objects.Object(i).ObjectId);
            }

            try
            {
#if WOODNEST_SUITE
                using (new WoodNest.CommandUndo(doc, "WoodNest 编号清理与内孔颜色"))
                    WoodNest.MachiningCurves.PrepareDrawing(doc);
#endif
                using (var drawing = new Drawing(doc,
#if WOODNEST_SUITE
                    true))
#else
                    false))
#endif
                using (var placement = new Placement(mm, width, doc.ModelAbsoluteTolerance, reinforced, greenEngraving,
#if WOODNEST_SUITE
                    true))
#else
                    false))
#endif
                {
                    drawing.Read(selected);
                    UncutHighlight.Clear(doc);
                    foreach (string detail in drawing.SkipDetails) RhinoApp.WriteLine(detail);
                    if (drawing.EditableCount == 0)
                    {
                        RhinoApp.WriteLine("所选对象没有可加工的黑色刀线。");
                        if (drawing.Curves.Any(cut => cut.Selected && cut.BlackCut))
                            ShowPartReview(doc, placement, placement.Plan(drawing.Curves));
                        return Result.Nothing;
                    }
                    List<Node> nodes = placement.Plan(drawing.Curves);
                    if (placement.IgnoredMicroSegments > 0)
                        RhinoApp.WriteLine("分析轮廓时略过 {0} 段图纸容差内的微线。", placement.IgnoredMicroSegments);
                    if (placement.RecoveredOutlines > 0)
                        RhinoApp.WriteLine("识别碎线外轮廓 {0} 件，按整件限制节点数。", placement.RecoveredOutlines);
                    if (placement.RotatedCircles > 0)
                        RhinoApp.WriteLine("{0} 个圆件的四分点附近有邻线，四点已同步转位。", placement.RotatedCircles);
                    if (placement.BlockedCircles > 0)
                        RhinoApp.WriteLine("{0} 个圆件无法找到安全的四等分位置。请检查重线或相邻刀线。", placement.BlockedCircles);
                    if (placement.UnresolvedContours > 0)
                        RhinoApp.WriteLine("{0} 组碎线无法确认闭合外轮廓，已暂停加工并标亮。", placement.UnresolvedContours);
                    if (placement.ReferenceParts > 0)
                        RhinoApp.WriteLine("已匹配参考图的排版件 {0} 个，按参考横跨线落点。", placement.ReferenceParts);
                    if (placement.LongestFallbacks > 0)
                        RhinoApp.WriteLine("{0} 件改用最长安全直边布置节点。", placement.LongestFallbacks);
                    if (nodes.Count == 0)
                    {
                        if (drawing.DuplicateCount > 0)
                        {
                            drawing.Apply(nodes, width, mm, placement.Accuracy);
                            RhinoApp.WriteLine("已清除 {0} 条完全重合的选中刀线。", drawing.DuplicateCount);
                        }
                        RhinoApp.WriteLine("未找到可用落点。保留检测到已有节点的轮廓 {0} 个。",
                            placement.CompletedContours);
                        ShowPartReview(doc, placement, nodes);
                        return drawing.DuplicateCount > 0 ? Result.Success : Result.Nothing;
                    }

                    RhinoApp.WriteLine("拟生成 {0} 个节点（{1}）。检测到已有节点的轮廓 {2} 个。",
                        nodes.Count, WidthSummary(nodes), placement.CompletedContours);
                    if (!Preview(doc, nodes)) return Result.Cancel;
                    int count;
                    try { count = drawing.Apply(nodes, width, mm, placement.Accuracy); }
                    catch
                    {
                        ShowPartReview(doc, placement, new List<Node>());
                        throw;
                    }
                    RhinoApp.WriteLine("已生成 {0} 个节点（{1}）。", count, WidthSummary(nodes.Where(node => node.Included)));
                    if (drawing.DuplicateCount > 0)
                        RhinoApp.WriteLine("已清除 {0} 条完全重合的选中刀线。", drawing.DuplicateCount);
                    ShowPartReview(doc, placement, nodes);
                    return count > 0 || drawing.DuplicateCount > 0 ? Result.Success : Result.Nothing;
                }
            }
            catch (Exception error)
            {
                RhinoApp.WriteLine("打节点失败。{0}", error.Message);
                return Result.Failure;
            }
        }

        private static string WidthSummary(IEnumerable<Node> nodes)
        {
            return string.Join("、", nodes.GroupBy(node => node.WidthMm).OrderBy(group => group.Key)
                .Select(group => string.Format("{0:0.00} mm × {1}", group.Key, group.Count())));
        }

        private static void ShowPartReview(RhinoDoc doc, Placement placement, List<Node> nodes)
        {
            List<PartReview> review = placement.ReviewParts(nodes);
            UncutHighlight.Show(doc, review);
            if (review.Count > 0)
                RhinoApp.WriteLine("红色高亮 {0} 件。单击红色轮廓或标注可取消单件高亮。批量清除可运行 WoodDieNodeClearHighlight。", review.Count);
            if (review.Any(placement.NeedsGreenLineReview))
                RhinoApp.WriteLine("有纯绿线挡住圆件节点。若 RGB 0,255,0 是刻线，重试时可将「绿线用途」切为「刻线」。");
            int widthConflicts = review.Count(part => part.ConflictingWidths != null);
            foreach (var group in review.Where(part => part.Reason != null).GroupBy(part => part.Reason))
                RhinoApp.WriteLine("{0} 件。{1}。", group.Count(), group.Key);
            if (widthConflicts > 0)
                RhinoApp.WriteLine("{0} 件已有断口宽度与当前材料规则不符，已暂停这些零件的自动补点。", widthConflicts);
        }

        private static bool Preview(RhinoDoc doc, List<Node> nodes)
        {
            var display = new NodePreview(doc, nodes) { Enabled = true };
            try
            {
                doc.Views.Redraw();
                using (var input = new GetPoint())
                {
                    input.SetCommandPrompt("橙点为普通节点，蓝点为 0.35 mm。点击排除或恢复，成对同步。Enter 确认，Esc 取消");
                    input.AcceptNothing(true);
                    input.PermitObjectSnap(false);
                    int apply = input.AddOption("Apply");
                    int reset = input.AddOption("Reset");
                    while (true)
                    {
                        GetResult result = input.Get();
                        if (result == GetResult.Nothing) return true;
                        if (result == GetResult.Option)
                        {
                            if (input.OptionIndex() == apply) return true;
                            if (input.OptionIndex() == reset)
                                foreach (Node node in nodes) node.Included = true;
                        }
                        else if (result == GetResult.Point)
                        {
                            var view = input.View();
                            if (view != null) ToggleClosest(nodes, view.ActiveViewport, input.Point());
                        }
                        else return false;
                        doc.Views.Redraw();
                    }
                }
            }
            finally
            {
                display.Enabled = false;
                doc.Views.Redraw();
            }
        }

        private static void ToggleClosest(IEnumerable<Node> nodes, RhinoViewport viewport, Point3d point)
        {
            Point2d click = viewport.WorldToClient(point);
            double best = 14;
            Node closest = null;
            foreach (Node node in nodes)
            {
                double distance = click.DistanceTo(viewport.WorldToClient(node.Center));
                if (distance >= best) continue;
                best = distance;
                closest = node;
            }
            if (closest == null) return;
            bool include = !closest.Included;
            foreach (Node node in nodes)
                if (node == closest || (closest.Pair != null && node.Pair == closest.Pair)) node.Included = include;
        }
    }

    internal sealed class NodePreview : DisplayConduit
    {
        private readonly uint docId;
        private readonly List<Node> nodes;

        internal NodePreview(RhinoDoc doc, List<Node> nodes)
        {
            docId = doc.RuntimeSerialNumber;
            this.nodes = nodes;
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            if (e.RhinoDoc == null || e.RhinoDoc.RuntimeSerialNumber != docId) return;
            foreach (Node node in nodes)
                e.Display.DrawPoint(node.Center, PointStyle.Simple, node.Included ? 6f : 4f,
                    !node.Included ? Color.LightGray : node.WidthMm == 0.35 ? Color.DeepSkyBlue : Color.DarkOrange);
        }
    }
}
