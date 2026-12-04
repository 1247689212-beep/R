using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace WoodDieNode
{
    internal sealed class Drawing : IDisposable
    {
        private sealed class Item
        {
            internal RhinoObject Source;
            internal InstanceObject Block;
            internal List<Item> Children;
            internal CutCurve Cut;
            internal Transform ToLocal;
            internal List<Curve> Fragments;
            internal string WidthLabel;
            internal bool Changed;
            internal bool Redundant { get; set; }
        }

        private const string NodeTag = "WoodDieNode.GapMm";
        private static readonly HashSet<string> AuxiliaryLayers = new HashSet<string>(
            new[] { "TXT", "Defpoints", "压痕", "验证", "先切", "分割", "慢切", "压痕编号", "打标" },
            StringComparer.OrdinalIgnoreCase);

        private readonly RhinoDoc doc;
        private readonly bool relocateSeam;
        private readonly List<Item> roots = new List<Item>();
        private readonly List<Item> curves = new List<Item>();
        private readonly Dictionary<string, int> skipped = new Dictionary<string, int>();

        internal Drawing(RhinoDoc doc) : this(doc, false) { }

        internal Drawing(RhinoDoc doc, bool relocateSeam)
        {
            this.doc = doc;
            this.relocateSeam = relocateSeam;
        }

        internal IEnumerable<CutCurve> Curves { get { return curves.Where(item => !item.Redundant).Select(item => item.Cut); } }
        internal int EditableCount { get { return curves.Count(item => !item.Redundant && item.Cut.Editable); } }
        internal int DuplicateCount { get; private set; }
        internal IEnumerable<string> SkipDetails
        {
            get { return skipped.OrderByDescending(entry => entry.Value).Take(5)
                .Select(entry => string.Format("{0} 个对象。{1}", entry.Value, entry.Key)); }
        }

        internal void Read(HashSet<Guid> selected)
        {
            var filter = new ObjectEnumeratorSettings {
                ActiveObjects = true, NormalObjects = true, LockedObjects = true, HiddenObjects = false,
                IdefObjects = false, ObjectTypeFilter = ObjectType.Curve | ObjectType.InstanceReference
            };
            var unmatched = new HashSet<Guid>(selected);
            foreach (RhinoObject obj in doc.Objects.GetObjectList(filter))
            {
                bool picked = unmatched.Remove(obj.Id);
                if (obj.Attributes.Space == ActiveSpace.PageSpace)
                {
                    Skip(picked, "对象位于图纸空间。请使用模型空间中的刀线。");
                    continue;
                }
                roots.Add(ReadItem(obj, Transform.Identity, null, picked, null, 0, null));
            }
            foreach (Guid id in unmatched) Skip(true, "对象不可见或未纳入当前模型的可编辑选择。");
#if WOODNEST_SUITE
            CleanSelectedCuts();
#endif
        }

        private Item ReadItem(RhinoObject obj, Transform world, Color? parentColor, bool selected,
            string readOnly, int depth, Item blockGroup)
        {
            var item = new Item { Source = obj, Block = obj as InstanceObject };
            ObjectAttributes attributes = obj.Attributes;
            Layer layer = doc.Layers[attributes.LayerIndex];
            if (obj.IsHidden || layer == null || depth >= 64)
            {
                Skip(selected, "对象处于隐藏状态，或图层、图块无法读取。");
                return item;
            }
            for (Layer current = layer; current != null; current = doc.Layers.FindId(current.ParentLayerId))
            {
                if (!current.IsVisible)
                {
                    Skip(selected, "图层「" + current.Name + "」已隐藏。");
                    return item;
                }
                if (current.IsLocked) readOnly = "图层「" + current.Name + "」已锁定。";
                if (current.ParentLayerId == Guid.Empty) break;
            }

            if (obj.IsLocked) readOnly = "对象已锁定。";
            if (obj.IsReference) readOnly = "对象属于外部参照。";
            Color color = ResolveColor(obj, layer, parentColor);
            if (item.Block != null)
            {
                InstanceDefinition definition = item.Block.InstanceDefinition;
                if (definition == null) return item;
                if (definition.UpdateType != InstanceDefinitionUpdateType.Static) readOnly = "对象属于链接图块。";
                Transform next = world * item.Block.InstanceXform;
                item.Children = new List<Item>();
                foreach (RhinoObject child in definition.GetObjects())
                    item.Children.Add(ReadItem(child, next, color, selected, readOnly, depth + 1, item));
                return item;
            }

            Curve source = obj.Geometry as Curve;
            if (source == null || !source.IsValid)
            {
                Skip(selected, "对象不是有效刀线曲线。");
                return item;
            }
            Transform inverse;
            if (!world.TryGetInverse(out inverse))
            {
                Skip(selected, "无法读取图块变换。");
                return item;
            }
            Curve geometry = MakeWorldCurve(source, world);
            if (geometry == null)
            {
                Skip(selected, "刀线几何无法转换。");
                return item;
            }

            bool protectedLayer = AuxiliaryLayers.Contains(layer.Name);
#if WOODNEST_SUITE
            string cutRole = attributes.GetUserString(WoodNest.MachiningCurves.CutRole);
            protectedLayer |= WoodNest.NestInput.IsAuxiliary(obj) || cutRole == WoodNest.MachiningCurves.Hole;
#endif
            bool pureBlack = color.R == 0 && color.G == 0 && color.B == 0;
            if (protectedLayer) Skip(selected, "图层「" + layer.Name + "」属于受保护的辅助图层。");
            else if (readOnly != null) Skip(selected, readOnly);
            else if (!pureBlack) Skip(selected, string.Format("图层「{0}」，刀线颜色 RGB {1},{2},{3}（{4}）。要求 RGB 0,0,0。",
                layer.Name, color.R, color.G, color.B, ColorSourceName(attributes.ColorSource)));
            bool black = pureBlack && !protectedLayer;
            item.ToLocal = inverse;
            item.Cut = new CutCurve {
                Geometry = geometry, BlackCut = black, Selected = selected,
                Editable = black && selected && readOnly == null,
                PureGreen = color.R == 0 && color.G == 255 && color.B == 0,
                PreviouslyCut = attributes.GetUserString(NodeTag) != null, BlockGroup = blockGroup
            };
            string prior = attributes.GetUserString(NodeTag);
            if (prior != null)
            {
                double width;
                item.Cut.PriorWidths = prior.Split('/').Where(value => double.TryParse(value,
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out width))
                    .Select(value => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
                    .Where(value => value >= .1 && value <= 1).ToArray();
            }
#if WOODNEST_SUITE
            item.Cut.Engraving = cutRole == WoodNest.MachiningCurves.Engraving || (protectedLayer && (!string.IsNullOrEmpty(attributes.GetUserString("WoodNest.MarkOwner")) ||
                !string.IsNullOrEmpty(attributes.GetUserString("WoodNest.MarkSource"))));
            item.Cut.PartKey = attributes.GetUserString(WoodNest.MachiningCurves.PartKey);
            string partNumber = attributes.GetUserString("WoodNest.Part");
            if (string.IsNullOrEmpty(item.Cut.PartKey) && !string.IsNullOrEmpty(partNumber))
                item.Cut.PartKey = layer.Id + "/" + attributes.GetUserString("WoodNest.Panel") + "/" + partNumber;
#endif
            curves.Add(item);
            return item;
        }

#if WOODNEST_SUITE
        private void CleanSelectedCuts()
        {
            double mm = RhinoMath.UnitScale(UnitSystem.Millimeters, doc.ModelUnitSystem);
            double tolerance = Math.Min(doc.ModelAbsoluteTolerance, .002 * mm);
            double coincident = Math.Min(tolerance, .000001 * mm);
            var closed = new Dictionary<Curve, BoundingBox>();
            using (var index = new RTree())
                for (int i = 0; i < curves.Count; i++)
                {
                    Item item = curves[i];
                    if (!item.Cut.Editable) continue;
                    Curve clean = null;
                    try { clean = WoodNest.MachiningCurves.CleanCopy(item.Cut.Geometry, tolerance, !item.Cut.PreviouslyCut); }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    if (clean == null)
                    {
                        item.Cut.Editable = false;
                        Skip(true, "刀线投影或清洗后无效，已跳过。");
                        continue;
                    }
                    item.Cut.Geometry.Dispose();
                    item.Cut.Geometry = clean;
                    var box = clean.GetBoundingBox(true);
                    index.Search(new Sphere(box.Center, 2 * coincident), (sender, hit) =>
                    {
                        Item previous = curves[hit.Id];
                        if (previous.Cut.BlockGroup != item.Cut.BlockGroup || previous.Cut.PartKey != item.Cut.PartKey ||
                            previous.Source.Attributes.LayerIndex != item.Source.Attributes.LayerIndex ||
                            previous.Cut.PreviouslyCut != item.Cut.PreviouslyCut ||
                            !WoodFilletR13.InputPipeline.Duplicate(clean, previous.Cut.Geometry, coincident)) return;
                        item.Redundant = true;
                        DuplicateCount++;
                        hit.Cancel = true;
                    });
                    if (item.Redundant) continue;
                    index.Insert(box.Center, i);
                    if (clean.IsClosed) closed.Add(clean, box);
                }
            foreach (Item item in curves.Where(item => !item.Redundant && item.Cut.Editable && item.Cut.Geometry.IsClosed))
            {
                string role = item.Source.Attributes.GetUserString(WoodNest.MachiningCurves.CutRole);
                bool hole = role == WoodNest.MachiningCurves.Hole || (role == null &&
                    WoodNest.MachiningCurves.InsideOddNumber(item.Cut.Geometry, closed, tolerance));
                WoodNest.MachiningCurves.Orient(item.Cut.Geometry, hole);
            }
        }
#endif

        private void Skip(bool selected, string description)
        {
            if (!selected) return;
            int count;
            skipped.TryGetValue(description, out count);
            skipped[description] = count + 1;
        }

        private static string ColorSourceName(ObjectColorSource source)
        {
            switch (source)
            {
                case ObjectColorSource.ColorFromObject: return "按物件";
                case ObjectColorSource.ColorFromParent: return "随图块";
                case ObjectColorSource.ColorFromMaterial: return "按材质";
                default: return "按图层";
            }
        }

        private static Color ResolveColor(RhinoObject obj, Layer layer, Color? parentColor)
        {
            ObjectAttributes attributes = obj.Attributes;
            switch (attributes.ColorSource)
            {
                case ObjectColorSource.ColorFromObject: return attributes.ObjectColor;
                case ObjectColorSource.ColorFromParent: return parentColor ?? layer.Color;
                case ObjectColorSource.ColorFromMaterial:
                    Material material = obj.GetMaterial(true);
                    return material == null ? layer.Color : material.DiffuseColor;
                default: return layer.Color;
            }
        }

        private static Curve MakeWorldCurve(Curve source, Transform world)
        {
            // ArcCurve cannot represent a circle after a nonuniform block scale.
            Curve curve = world.SimilarityType == TransformSimilarityType.NotSimilarity
                ? source.ToNurbsCurve() : source.DuplicateCurve();
            if (curve != null && curve.Transform(world) && curve.IsValid) return curve;
            if (curve != null) curve.Dispose();
            return null;
        }

        internal int Apply(IEnumerable<Node> selectedNodes, double widthMm, double mm, double accuracy)
        {
            if (RhinoApp.InvokeRequired) throw new InvalidOperationException("节点写入必须在 Rhino 主线程执行。");
            Node[] included = selectedNodes.Where(node => node.Included).ToArray();
#if WOODNEST_SUITE
            if (included.Length > 0) WoodNest.NativeDwgScheme.Apply(doc);
#endif
            if (included.Any(node =>
                (node.WidthMm != widthMm && !(widthMm == 0.30 && node.WidthMm == 0.35)) ||
                Math.Abs(node.Spans.Sum(span => span.End - span.Start) - node.WidthMm * mm) > accuracy))
                throw new InvalidOperationException("断口规划长度校验失败。");
            var groups = included.SelectMany(node => node.Spans.Select(span => new { Span = span, node.WidthMm }))
                .GroupBy(entry => entry.Span.Cut).ToDictionary(group => group.Key);
            foreach (Item item in curves)
            {
                if (!groups.ContainsKey(item.Cut)) continue;
                var entries = groups[item.Cut];
                PrepareFragments(item, entries.Select(entry => entry.Span).OrderBy(span => span.Start).ToList(), accuracy);
                item.WidthLabel = string.Join("/", entries.Select(entry => entry.WidthMm).Distinct().OrderBy(value => value)
                    .Select(value => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));
                item.Changed = true;
            }
            foreach (Item item in roots) MarkChangedBlocks(item);

            var additions = new List<Guid>();
            var deletions = new List<RhinoObject>();
            var definitions = new List<int>();
            var changed = roots.Where(item => item.Changed || item.Redundant).ToArray();
            bool redraw = doc.Views.RedrawEnabled;
            uint undo = doc.UndoRecordingIsActive ? 0 : doc.BeginUndoRecord("WoodDieNode");
            try
            {
                doc.Views.RedrawEnabled = false;
                foreach (Item item in changed)
                {
                    if (item.Redundant) continue;
#if WOODNEST_SUITE
                    int first = additions.Count;
#endif
                    if (item.Block != null)
                    {
                        int index = CopyBlock(item, definitions);
                        using (ObjectAttributes attributes = CopyAttributes(item.Source, null))
                            Add(doc.Objects.AddInstanceObject(index, item.Block.InstanceXform, attributes), additions);
                    }
                    else
                    {
                        using (ObjectAttributes attributes = CopyAttributes(item.Source, item.WidthLabel))
                            foreach (Curve fragment in item.Fragments)
                                Add(doc.Objects.AddCurve(fragment, attributes), additions);
                    }
#if WOODNEST_SUITE
                    WoodNest.MachiningCurves.JoinGroup(doc, WoodNest.MachiningCurves.GroupOf(doc, item.Source), additions.Skip(first));
#endif
                }
                foreach (Item item in changed)
                {
                    if (!doc.Objects.Delete(item.Source, true))
                        throw new InvalidOperationException("无法替换选中的原曲线或块。");
                    deletions.Add(item.Source);
                }
            }
            catch
            {
                bool restored = true;
                foreach (RhinoObject obj in deletions) restored &= doc.Objects.Undelete(obj);
                foreach (Guid id in additions) restored &= doc.Objects.Delete(id, true);
                for (int i = definitions.Count - 1; i >= 0; i--)
                    restored &= doc.InstanceDefinitions.Delete(definitions[i], false, true);
                if (!restored) RhinoApp.WriteLine("自动回滚未完成，请执行 Rhino 的 Undo。");
                throw;
            }
            finally
            {
                try { if (undo != 0) doc.EndUndoRecord(undo); }
                finally
                {
                    doc.Views.RedrawEnabled = redraw;
                    if (redraw) doc.Views.Redraw();
                }
            }
#if WOODNEST_SUITE
            WoodNest.MachiningCurves.SelectNew(doc, additions);
#endif
            return included.Length;
        }

        private void PrepareFragments(Item item, List<GapSpan> gaps, double accuracy)
        {
            Curve curve = item.Cut.Geometry;
            item.Fragments = new List<Curve>();
            double length = curve.GetLength();
            if (relocateSeam && curve.IsClosed) SplitClosed(curve, gaps, length, accuracy, item.Fragments);
            else TrimFragments(curve, gaps, length, accuracy, item.Fragments);

#if WOODNEST_SUITE
            if (item.ToLocal.SimilarityType != TransformSimilarityType.NotSimilarity)
                for (int i = 0; i < item.Fragments.Count; i++)
                {
                    var ready = WoodNest.LaserCurves.ForModel(item.Fragments[i], accuracy, accuracy / .0001);
                    item.Fragments[i].Dispose(); item.Fragments[i] = ready;
                }
#endif
            double kept = item.Fragments.Sum(fragment => fragment.GetLength());
            if (Math.Abs(length - kept - gaps.Sum(gap => gap.End - gap.Start)) > accuracy * (gaps.Count + 1))
                throw new InvalidOperationException("断口总长度校验失败。");
            foreach (Curve fragment in item.Fragments)
                if (!fragment.Transform(item.ToLocal) || !fragment.IsValid)
                    throw new InvalidOperationException("无法在块的局部坐标中保存刀线。");
        }

        private static void TrimFragments(Curve curve, List<GapSpan> gaps, double length, double accuracy, List<Curve> fragments)
        {
            double start = curve.Domain.T0;
            double cursor = 0;
            foreach (GapSpan gap in gaps)
            {
                double left, right;
                if (gap.Start < cursor - accuracy || gap.End > length + accuracy)
                    throw new InvalidOperationException("无法按指定长度精确生成断口。");
                if (Math.Abs(gap.Start - cursor) <= accuracy) left = start;
                else if (!curve.LengthParameter(gap.Start, out left))
                    throw new InvalidOperationException("无法读取断口起点。");
                if (Math.Abs(gap.End - length) <= accuracy) right = curve.Domain.T1;
                else if (!curve.LengthParameter(gap.End, out right))
                    throw new InvalidOperationException("无法读取断口终点。");
                if (right <= left || left < start ||
                    Math.Abs(curve.GetLength(new Interval(left, right)) - (gap.End - gap.Start)) > accuracy)
                    throw new InvalidOperationException("无法按指定长度精确生成断口。");
                if (left > start) AddTrim(fragments, curve.Trim(start, left));
                start = right;
                cursor = gap.End;
            }
            if (start < curve.Domain.T1) AddTrim(fragments, curve.Trim(start, curve.Domain.T1));
            if (curve.IsClosed && gaps[0].Start > accuracy && cursor < length - accuracy)
            {
                int last = fragments.Count - 1;
                Curve tail = fragments[last];
                Curve head = fragments[0];
                Curve[] merged = Curve.JoinCurves(new[] { tail, head }, accuracy, true);
                if (merged == null || merged.Length != 1 || !merged[0].IsValid || merged[0].IsClosed)
                {
                    if (merged != null)
                        foreach (Curve piece in merged) piece.Dispose();
                    throw new InvalidOperationException("无法连接闭合曲线在原接缝处的保留部分。");
                }
                fragments.RemoveAt(last);
                fragments[0] = merged[0];
                tail.Dispose();
                head.Dispose();
            }

        }

        private static void SplitClosed(Curve source, List<GapSpan> gaps, double length, double accuracy, List<Curve> fragments)
        {
            double seamLength = 0, longest = 0, lastEnd = 0;
            foreach (GapSpan gap in gaps)
            {
                if (gap.Start < lastEnd - accuracy || gap.End > length + accuracy || gap.End <= gap.Start)
                    throw new InvalidOperationException("断口区间无效。");
                lastEnd = gap.End;
            }
            for (int i = 0; i < gaps.Count; i++)
            {
                double next = i + 1 < gaps.Count ? gaps[i + 1].Start : gaps[0].Start + length;
                double available = next - gaps[i].End;
                if (available <= longest) continue;
                longest = available;
                seamLength = (gaps[i].End + available / 2) % length;
            }
            if (longest <= 2 * accuracy) throw new InvalidOperationException("没有可安全转移接缝的保留刀线。");
            double seam, corner, lastCorner = source.Domain.T0;
            if (!source.LengthParameter(seamLength, out seam)) throw new InvalidOperationException("无法读取新接缝。");
            double bestCorner = longest / 4;
            while (source.GetNextDiscontinuity(Continuity.G1_continuous, lastCorner, source.Domain.T1, out corner))
            {
                if (corner <= lastCorner || corner >= source.Domain.T1) break;
                lastCorner = corner;
                double at = source.GetLength(new Interval(source.Domain.T0, corner));
                double clearance = gaps.Min(gap => Math.Min(DistanceOnLoop(at, gap.Start, length), DistanceOnLoop(at, gap.End, length)));
                if (clearance <= bestCorner || gaps.Any(gap => at >= gap.Start && at <= gap.End)) continue;
                seam = corner; seamLength = at; bestCorner = clearance;
            }
            var moved = new List<Interval>();
            foreach (GapSpan gap in gaps)
            {
                double start = (gap.Start - seamLength + length) % length;
                moved.Add(new Interval(start, start + gap.End - gap.Start));
            }
            var merged = new List<Interval>();
            foreach (Interval gap in moved.OrderBy(gap => gap.T0))
            {
                if (gap.T0 <= accuracy || gap.T1 >= length - accuracy)
                    throw new InvalidOperationException("新接缝落入断口。");
                int last = merged.Count - 1;
                if (last >= 0 && gap.T0 - merged[last].T1 <= accuracy)
                    merged[last] = new Interval(merged[last].T0, gap.T1);
                else merged.Add(gap);
            }
            using (var curve = source.DuplicateCurve())
            {
                if (!curve.ChangeClosedCurveSeam(seam))
                    throw new InvalidOperationException("无法转移闭合刀线的接缝。");
                var points = new List<Point3d>();
                var parameters = new List<double>();
                foreach (Interval gap in merged)
                    foreach (double at in new[] { gap.T0, gap.T1 })
                    {
                        double t;
                        if (!curve.LengthParameter(at, out t)) throw new InvalidOperationException("无法读取断口弧长位置。");
                        Point3d point = curve.PointAt(t);
                        if (point.DistanceTo(source.PointAtLength((seamLength + at) % length)) > accuracy)
                            throw new InvalidOperationException("转移接缝改变了断口端点。");
                        parameters.Add(t);
                        points.Add(point);
                    }
                var split = curve.Split(parameters);
                if (split == null || split.Length < 2)
                    throw new InvalidOperationException("接缝已转移，Rhino 未能按断口分割刀线。");
                try
                {
                    var kept = new List<Curve>();
                    var removed = new HashSet<int>();
                    foreach (var segment in split)
                    {
                        int gap = merged.FindIndex(interval =>
                        {
                            int index = merged.IndexOf(interval);
                            return segment.PointAtStart.DistanceTo(points[index * 2]) <= accuracy &&
                                segment.PointAtEnd.DistanceTo(points[index * 2 + 1]) <= accuracy &&
                                Math.Abs(segment.GetLength() - interval.Length) <= accuracy;
                        });
                        if (gap >= 0) removed.Add(gap);
                        else kept.Add(segment);
                    }
                    if (removed.Count != merged.Count) throw new InvalidOperationException("分割后未找到全部目标断口。");
                    if (kept.Count == merged.Count + 1)
                    {
                        var head = kept.FirstOrDefault(c => c.PointAtStart.DistanceTo(curve.PointAtStart) <= accuracy);
                        var tail = kept.FirstOrDefault(c => c.PointAtEnd.DistanceTo(curve.PointAtEnd) <= accuracy);
                        if (head == null || tail == null || head == tail)
                            throw new InvalidOperationException("无法识别新接缝的两侧。");
                        Curve[] joined = Curve.JoinCurves(new[] { tail, head }, accuracy, true);
                        if (joined == null || joined.Length != 1)
                        {
                            if (joined != null) foreach (Curve piece in joined) piece.Dispose();
                            throw new InvalidOperationException("无法合并新接缝的保留段。");
                        }
                        AddTrim(fragments, joined[0]);
                        kept.Remove(head); kept.Remove(tail);
                    }
                    foreach (Curve part in kept) AddTrim(fragments, part.DuplicateCurve());
                    if (fragments.Count != merged.Count)
                        throw new InvalidOperationException("保留刀线段数量与断口不符。");
                }
                finally { foreach (Curve piece in split) piece.Dispose(); }
            }
        }

        private static double DistanceOnLoop(double a, double b, double length)
        {
            double distance = Math.Abs(a - b);
            return Math.Min(distance, length - distance);
        }

        private static void AddTrim(List<Curve> fragments, Curve curve)
        {
            if (curve == null || !curve.IsValid || curve.IsClosed)
            {
                if (curve != null) curve.Dispose();
                throw new InvalidOperationException("截取刀线失败。");
            }
            fragments.Add(curve);
        }

        private static void MarkChangedBlocks(Item item)
        {
            if (item.Children == null) return;
            foreach (Item child in item.Children) MarkChangedBlocks(child);
            item.Changed = item.Children.Any(child => child.Changed || child.Redundant);
        }

        private int CopyBlock(Item item, List<int> definitions)
        {
            var geometry = new List<GeometryBase>();
            var attributes = new List<ObjectAttributes>();
            var temporary = new List<GeometryBase>();
            try
            {
                foreach (Item child in item.Children)
                {
                    if (child.Redundant) continue;
                    if (child.Fragments != null)
                    {
                        foreach (Curve piece in child.Fragments)
                        {
                            geometry.Add(piece);
                            attributes.Add(CopyAttributes(child.Source, child.WidthLabel));
                        }
                    }
                    else
                    {
                        GeometryBase copy;
                        if (child.Block == null) copy = child.Source.DuplicateGeometry();
                        else
                        {
                            Guid id = child.Changed
                                ? doc.InstanceDefinitions[CopyBlock(child, definitions)].Id
                                : child.Block.InstanceDefinition.Id;
                            copy = new InstanceReferenceGeometry(id, child.Block.InstanceXform);
                        }
                        if (copy == null) throw new InvalidOperationException("无法复制块中的对象。");
                        temporary.Add(copy);
                        geometry.Add(copy);
                        attributes.Add(CopyAttributes(child.Source, null));
                    }
                }
                string name = item.Block.InstanceDefinition.Name + "-节点-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                int index = doc.InstanceDefinitions.Add(name, item.Block.InstanceDefinition.Description,
                    Point3d.Origin, geometry, attributes);
                if (index < 0) throw new InvalidOperationException("无法创建处理后的块定义。");
                definitions.Add(index);
                return index;
            }
            finally
            {
                foreach (GeometryBase copy in temporary) copy.Dispose();
                foreach (ObjectAttributes copy in attributes) copy.Dispose();
            }
        }

        private static ObjectAttributes CopyAttributes(RhinoObject source, string widthLabel)
        {
            ObjectAttributes attributes = source.Attributes.Duplicate();
            attributes.ObjectId = Guid.Empty;
            if (widthLabel != null)
            {
                attributes.SetUserString(NodeTag, widthLabel);
                attributes.SetUserString("IsTabbed", "1");
            }
            return attributes;
        }

        private static void Add(Guid id, List<Guid> additions)
        {
            if (id == Guid.Empty) throw new InvalidOperationException("Rhino 无法写入处理后的曲线或块。");
            additions.Add(id);
        }

        public void Dispose()
        {
            foreach (Item item in curves)
            {
                item.Cut.Geometry.Dispose();
                if (item.Fragments != null)
                    foreach (Curve fragment in item.Fragments) fragment.Dispose();
            }
        }
    }
}
