using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace WoodNest
{
    [Guid("0957431d-028a-46d2-bbbb-9e2206f71001")]
    public sealed class WoodNestFlattenCommand : Command
    {
        public override string EnglishName { get { return "WoodNestFlatten"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            MachiningCurves.RequireUiThread();
            double mm = RhinoMath.UnitScale(doc.ModelUnitSystem, UnitSystem.Millimeters);
            if (doc.ModelUnitSystem == UnitSystem.None || doc.ModelUnitSystem == UnitSystem.CustomUnits ||
                !RhinoMath.IsValidDouble(mm) || mm <= 0)
            {
                RhinoApp.WriteLine("请先设置 Rhino 模型长度单位。");
                return Result.Failure;
            }
            using (var pick = new GetObject())
            {
                pick.SetCommandPrompt("选择木板实体、弯曲中面、群组或块，回车铺平");
                pick.GeometryFilter = ObjectType.Brep | ObjectType.Surface | ObjectType.Extrusion |
                    ObjectType.InstanceReference | ObjectType.Curve;
                pick.EnablePreSelect(true, true);
                pick.GroupSelect = true;
                pick.SubObjectSelect = false;
                int option = pick.AddOptionList("Thickness", new[] { "Auto", "T2", "T25", "T3", "T4" }, 0);
                double requested = 0;
                while (pick.GetMultiple(1, 0) == GetResult.Option)
                {
                    if (pick.OptionIndex() == option)
                        requested = FlatBoards.Sizes[pick.Option().CurrentListOptionIndex];
                }
                if (pick.CommandResult() != Result.Success) return pick.CommandResult();
                var boards = new List<FlatBoard>();
                var failed = new HashSet<Guid>();
                var cancellation = new CancellationTokenSource();
                var elapsed = Stopwatch.StartNew();
                EventHandler escape = (sender, args) => cancellation.Cancel();
                bool redraw = doc.Views.RedrawEnabled;
                RhinoApp.EscapeKeyPressed += escape;
                try
                {
                    doc.Views.RedrawEnabled = false;
                    var ids = new HashSet<Guid>();
                    var rejected = new List<string>();
                    var markWarnings = new List<string>();
                    var input = pick.Objects().Select(reference => reference.Object())
                        .Where(obj => obj != null && obj.Attributes.GetUserString(MachiningCurves.Stage) == null && ids.Add(obj.Id)).ToArray();
                    var done = new HashSet<string>(doc.Objects.GetObjectList(ObjectType.Brep | ObjectType.Extrusion | ObjectType.Surface)
                        .Where(o => o.Attributes.GetUserString(MachiningCurves.Stage) == MachiningCurves.Flat)
                        .Select(o => o.Attributes.GetUserString(MachiningCurves.Source)));
                    input = input.Where(obj => !done.Contains(obj.Id.ToString())).ToArray();
                    int reused;
                    Rhino.UI.StatusBar.ShowProgressMeter(0, Math.Max(1, input.Length), "WoodNest · 识别木板", true, true);
                    try
                    {
                        reused = FlatBoards.CollectBatch(input, mm, requested, boards, rejected, markWarnings,
                                failed, cancellation.Token, true);
                    }
                    finally { Rhino.UI.StatusBar.HideProgressMeter(); }
                    Guid[] written;
                    using (new CommandUndo(doc, "WoodNest 铺平与分层"))
                    {
                        MachiningCurves.PrepareDrawing(doc);
                        written = FlatBoards.WriteLinked(doc, boards, mm, rejected, markWarnings, true, failed, cancellation.Token);
                        FlatBoards.ShowOmissions(doc, input, written, failed);
                    }
                    foreach (var item in rejected) RhinoApp.WriteLine("跳过 " + item);
                    foreach (var item in markWarnings) RhinoApp.WriteLine(item);
                    if (reused > 0) RhinoApp.WriteLine("已复用 {0} 件相同木板的展开结果与轮廓。", reused);
                    if (written.Length == 0)
                    {
                        RhinoApp.WriteLine("WoodNestFlatten 没有可排入 {0} 的木板或弯曲中面。", FlatBoards.FrameSize);
                        return Result.Nothing;
                    }
                    RhinoApp.WriteLine("已铺平并排入 {0} {1} 件，跳过 {2} 项。",
                        FlatBoards.FrameSize, written.Length, rejected.Count);
                    MachiningCurves.SelectNew(doc, written);
                    return Result.Success;
                }
                catch (OperationCanceledException)
                {
                    RhinoApp.WriteLine("WoodNest 平铺已停止（耗时 {0:0.00} 秒）。", elapsed.Elapsed.TotalSeconds);
                    return Result.Cancel;
                }
                catch (Exception ex)
                {
                    RhinoApp.WriteLine("WoodNestFlatten: " + ex.Message);
                    return Result.Failure;
                }
                finally
                {
                    RhinoApp.EscapeKeyPressed -= escape;
                    cancellation.Dispose();
                    try
                    {
                        foreach (var board in boards) board.Dispose();
                        NativeWorker.StopAll();
                    }
                    finally
                    {
                        doc.Views.RedrawEnabled = redraw;
                        if (redraw) doc.Views.Redraw();
                    }
                }
            }
        }
    }

    internal sealed class FlatBoard : IDisposable
    {
        internal GeometryBase Geometry;
        internal BoundingBox Box;
        internal double Thickness;
        internal Guid Source;
        internal string Name;
        internal Transform? SourceToFlat;
        internal Brep BendSkin;
        internal Transform[] BendMarkMaps;
        internal int FeatureSide;
        internal Part Profile;
        internal readonly List<BoardMark> Marks = new List<BoardMark>();

        public void Dispose()
        {
            Geometry.Dispose();
            if (BendSkin != null) BendSkin.Dispose();
            if (Profile != null) foreach (var loop in Profile.Loops) loop.Dispose();
            foreach (var mark in Marks) mark.Curve.Dispose();
        }
    }

    internal sealed class BoardMark
    {
        internal Curve Curve;
        internal Color Color;
        internal Guid Source;
        internal bool Back;
        internal Point3d[] Preview;
    }

    internal static class FlatBoards
    {
        internal static readonly double[] Sizes = { 0, 2, 2.5, 3, 4 };
        internal const int FrameWidth = 450, FrameHeight = 300;
        internal static string FrameSize { get { return FrameWidth + " × " + FrameHeight + " mm 横向板框"; } }
        private const double ThicknessTolerance = .02; // millimeters

        internal static double StockThickness(double measured, double requested)
        {
            if (measured < 2 - Part.Tolerance)
                return requested == 0 && measured > Part.Tolerance ? Math.Round(measured, 3) : 0;
            return Sizes.Skip(1).FirstOrDefault(size => (requested == 0 || size == requested) &&
                Math.Abs(measured - size) <= (size == 4 ? .2 : ThicknessTolerance) + 1e-8);
        }

        internal static FlatBoard Prepare(GeometryBase geometry, double mm, double requested = 0)
        {
            return PrepareCancellable(geometry, mm, requested, CancellationToken.None);
        }

        private static FlatBoard PrepareCancellable(GeometryBase geometry, double mm, double requested, CancellationToken token)
        {
            MachiningCurves.RequireUiThread();
            token.ThrowIfCancellationRequested();
            if (!MachiningCurves.IsGeometrySafe(geometry, Part.Tolerance / mm))
                throw new InvalidOperationException("木板几何无效、退化或坐标非有限值。");
            var extrusion = geometry as Extrusion;
            Brep brep = extrusion == null ? geometry as Brep : extrusion.ToBrep();
            if (brep == null && geometry is Surface) brep = ((Surface)geometry).ToBrep();
            try
            {
                if (brep == null || !brep.IsValid)
                    throw new InvalidOperationException("需要有效的木板实体或弯曲中面。");
                if (!brep.IsSolid) return WithProfile(BentBoards.FromMidSurface(brep, mm, requested, token), mm);
                var timer = Stopwatch.StartNew();
                var axes = new List<Tuple<Plane, double>>();
                foreach (var face in brep.Faces)
                {
                    token.ThrowIfCancellationRequested();
                    if (timer.Elapsed.TotalSeconds >= 2) throw new InvalidOperationException("单件平铺搜索超过 2 秒，已保留原件。");
                    Plane plane;
                    if (!face.TryGetPlane(out plane, Part.Tolerance / mm)) continue;
                    using (var trimmed = face.DuplicateFace(false))
                    using (var area = AreaMassProperties.Compute(trimmed))
                    {
                        if (area == null) continue;
                        int axis = axes.FindIndex(old => Vector3d.CrossProduct(old.Item1.Normal, plane.Normal).Length < 1e-8);
                        if (axis < 0) axes.Add(Tuple.Create(plane, area.Area));
                        else if (area.Area > axes[axis].Item2) axes[axis] = Tuple.Create(plane, area.Area);
                    }
                }

                FlatBoard best = null;
                try
                {
                    double bestArea = 0;
                    foreach (var axis in axes.OrderByDescending(a => a.Item2))
                    {
                        token.ThrowIfCancellationRequested();
                        if (timer.Elapsed.TotalSeconds >= 2) throw new InvalidOperationException("单件平铺搜索超过 2 秒，已保留原件。");
                        if (best != null && bestArea - axis.Item2 > Math.Pow(Part.Tolerance / mm, 2)) break;
                        var plane = axis.Item1;
                        var box = geometry.GetBoundingBox(plane);
                        double thickness = StockThickness(box.Diagonal.Z * mm, requested);
                        if (thickness == 0) continue;

                        var copy = geometry.Duplicate();
                        try
                        {
                            var normal = plane.Normal;
                            // A stable sign avoids flipping already-horizontal stock.
                            if (normal.Z < -1e-8 || (Math.Abs(normal.Z) <= 1e-8 &&
                                (normal.Y < -1e-8 || (Math.Abs(normal.Y) <= 1e-8 && normal.X < 0))))
                                normal.Reverse();
                            var move = Transform.Rotation(normal, Vector3d.ZAxis, plane.Origin);
                            if (!copy.Transform(move)) continue;
                            var memberExtrusion = copy as Extrusion;
                            if (memberExtrusion != null &&
                                Vector3d.CrossProduct(memberExtrusion.PathTangent, Vector3d.ZAxis).Length > 1e-9)
                            {
                                copy = memberExtrusion.ToBrep();
                                memberExtrusion.Dispose();
                                if (copy == null) continue;
                            }
                            var bounds = copy.GetBoundingBox(true);
                            var lower = Transform.Translation(0, 0, -bounds.Min.Z);
                            if (!copy.Transform(lower) || !copy.IsValid) continue;
                            bounds = copy.GetBoundingBox(true);
                            if (Math.Abs(bounds.Min.Z * mm) > Part.Tolerance ||
                                StockThickness(bounds.Diagonal.Z * mm, requested) != thickness)
                                continue;
                            Part profile;
                            int side;
                            var toFlat = lower * move;
                            try { profile = Inventory.ReadBoard(copy, mm, 0, out side); }
                            catch (InvalidOperationException) { continue; }

                            if (side < 0)
                            {
                                foreach (var loop in profile.Loops) loop.Dispose();
                                var flip = Flip(bounds);
                                if (!copy.Transform(flip)) continue;
                                toFlat = flip * toFlat;
                                bounds = copy.GetBoundingBox(true);
                                profile = Inventory.ReadBoard(copy, mm, 0, out side);
                            }

                            if (best != null)
                            {
                                foreach (var loop in profile.Loops) loop.Dispose();
                                throw new InvalidOperationException("存在多个可用板面方向。可用 Thickness 指定实际板厚，或手动摆正后直接套料。");
                            }
                            best = new FlatBoard { Geometry = copy, Box = bounds, Thickness = thickness,
                                SourceToFlat = toFlat, FeatureSide = side, Profile = profile };
                            bestArea = axis.Item2;
                            copy = null;
                        }
                        finally { if (copy != null) copy.Dispose(); }
                    }
                    if (best == null) return WithProfile(BentBoards.FromSolid(brep, mm, requested, token), mm);
                    var result = best;
                    if (timer.Elapsed.TotalSeconds >= 2) throw new InvalidOperationException("单件平铺搜索超过 2 秒，已保留原件。");
                    best = null;
                    return result;
                }
                finally { if (best != null) best.Dispose(); }
            }
            finally { if (brep != null && !ReferenceEquals(geometry, brep)) brep.Dispose(); }
        }

        private static FlatBoard WithProfile(FlatBoard board, double mm)
        {
            try
            {
                board.Profile = Inventory.ReadPart(board.Geometry, mm, 0);
                return board;
            }
            catch
            {
                board.Dispose();
                throw;
            }
        }

        private sealed class BoardSource : IDisposable
        {
            internal RhinoObject Object;
            internal RhinoObject[] Siblings;
            internal Guid Root;
            internal string Name, Error, Key;
            internal Transform Instance, ToKey, FromKey;
            internal GeometryBase Geometry;
            internal Brep Normalized;
            internal BoardSource Master;
            internal FlatBoard Result;

            public void Dispose()
            {
                if (Result != null) Result.Dispose();
                if (Normalized != null) Normalized.Dispose();
                Geometry.Dispose();
            }
        }

        internal static int CollectBatch(RhinoObject[] input, double mm, double requested, List<FlatBoard> boards,
            List<string> rejected, List<string> warnings, ICollection<Guid> failed, CancellationToken token,
            bool reportTiming = false)
        {
            MachiningCurves.RequireUiThread();
            var sources = new List<BoardSource>();
            var timer = Stopwatch.StartNew();
            var stage = Stopwatch.StartNew();
            try
            {
                for (int i = 0; i < input.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var obj = input[i];
                    Capture(obj, Transform.Identity, obj.Id, null, 0, sources, failed, rejected, token);
                    if (timer.ElapsedMilliseconds < 100) continue;
                    Rhino.UI.StatusBar.UpdateProgressMeter(i + 1, true);
                    RhinoApp.Wait();
                    timer.Restart();
                }
                long read = stage.ElapsedMilliseconds;
                stage.Restart();
                int reused = PrepareBatch(sources, mm, requested, token);
                long flatten = stage.ElapsedMilliseconds;
                stage.Restart();
                foreach (var source in sources)
                {
                    token.ThrowIfCancellationRequested();
                    if (source.Result == null)
                        Reject(source.Root, source.Name, source.Error, failed, rejected);
                    else
                    {
                        try
                        {
                            var board = source.Result;
                            board.Source = source.Root;
                            board.Name = source.Name;
                            AttachMarks(source.Object, source.Siblings, source.Instance, board, mm, warnings, token);
                            boards.Add(board);
                            source.Result = null;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Reject(source.Root, source.Name, ex.Message, failed, rejected); }
                    }
                    if (timer.ElapsedMilliseconds < 100) continue;
                    RhinoApp.Wait();
                    timer.Restart();
                }
                if (reportTiming) RhinoApp.WriteLine("WoodNest 平铺耗时：读件 {0} ms，识别与展开 {1} ms，随件压痕 {2} ms。",
                    read, flatten, stage.ElapsedMilliseconds);
                return reused;
            }
            finally { foreach (var source in sources) source.Dispose(); }
        }

        private static void Capture(RhinoObject obj, Transform transform, Guid root, RhinoObject[] siblings, int depth,
            List<BoardSource> sources, ICollection<Guid> failed, List<string> rejected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (depth >= 64) throw new InvalidOperationException("块定义嵌套超出 64 层。");
                var block = obj as InstanceObject;
                if (block != null && block.InstanceDefinition != null)
                {
                    var members = block.InstanceDefinition.GetObjects();
                    foreach (var member in members)
                        Capture(member, transform * block.InstanceXform, root, members, depth + 1, sources, failed, rejected, token);
                    return;
                }
                if (!IsBoard(obj))
                {
                    var curve = obj.Geometry as Curve;
                    if (siblings == null && curve != null && !curve.IsClosed &&
                        (obj.Attributes.GetGroupList() ?? new int[0]).Length == 0 &&
                        !NestInput.IsAuxiliary(obj) && !IsGreen(obj.Attributes.DrawColor(obj.Document)))
                        Reject(root, obj.Name, "独立开线没有可铺平的木板几何。", failed, rejected);
                    return;
                }
                var geometry = obj.Geometry;
                if (!MachiningCurves.IsGeometrySafe(geometry, obj.Document.ModelAbsoluteTolerance))
                    throw new InvalidOperationException("木板几何无效、退化或坐标非有限值。");
                var copy = geometry.Duplicate();
                if (copy == null) throw new InvalidOperationException("无法复制原件几何。");
                sources.Add(new BoardSource { Object = obj, Siblings = siblings, Root = root, Name = obj.Name,
                    Instance = transform, Geometry = copy });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Reject(root, obj.Name, ex.Message, failed, rejected); }
        }

        private static int PrepareBatch(List<BoardSource> sources, double mm, double requested, CancellationToken token)
        {
            var pulse = Stopwatch.StartNew();
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!source.Instance.IsIdentity && !source.Geometry.Transform(source.Instance))
                        throw new InvalidOperationException("块实例变换失败。");
                }
                catch (Exception ex) { source.Error = ex.Message; continue; }
                try { Normalize(source, mm); }
                catch (Exception)
                {
                    // A failed duplicate check only disables reuse for this copy.
                    source.Key = null;
                }
            }

            var candidates = new Dictionary<string, List<BoardSource>>();
            var masters = new List<BoardSource>();
            foreach (var source in sources.Where(s => s.Error == null))
            {
                token.ThrowIfCancellationRequested();
                if (source.Key != null)
                {
                    List<BoardSource> bucket;
                    if (!candidates.TryGetValue(source.Key, out bucket))
                        candidates.Add(source.Key, bucket = new List<BoardSource>());
                    try { source.Master = bucket.FirstOrDefault(item =>
                        SameBoard(item.Normalized, source.Normalized, 1e-8 / mm)); }
                    catch (Exception) { source.Master = null; }
                    if (source.Master == null && bucket.Count < 12) bucket.Add(source);
                }
                if (source.Master == null) masters.Add(source);
            }

            foreach (var source in sources)
            {
                if (source.Normalized != null) source.Normalized.Dispose();
                source.Normalized = null;
            }
            foreach (var source in masters)
            {
                token.ThrowIfCancellationRequested();
                try { source.Result = PrepareCancellable(source.Geometry, mm, requested, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { source.Error = ex.Message; }
                if (pulse.ElapsedMilliseconds >= 100) { RhinoApp.Wait(); pulse.Restart(); }
            }
            int reused = 0;
            foreach (var source in sources.Where(s => s.Master != null))
            {
                token.ThrowIfCancellationRequested();
                if (source.Master.Result == null) { source.Error = source.Master.Error; continue; }
                try
                {
                    var master = source.Master.Result;
                    var map = source.Master.FromKey * source.ToKey;
                    // Preserve the rigid relationship between this copy and the prepared representative.
                    if (map.IsRigid(1e-8) != TransformRigidType.Rigid)
                        throw new InvalidOperationException("零件位姿无法安全复用。");
                    source.Result = new FlatBoard { Geometry = master.Geometry.Duplicate(),
                        Box = master.Box, Thickness = master.Thickness,
                        SourceToFlat = master.SourceToFlat.HasValue ? master.SourceToFlat.Value * map : (Transform?)null,
                        FeatureSide = master.FeatureSide };
                    if (master.BendSkin != null)
                    {
                        source.Result.BendSkin = master.BendSkin.DuplicateBrep();
                        source.Result.BendMarkMaps = master.BendMarkMaps.Select(transform => transform * map).ToArray();
                        foreach (var mark in master.Marks)
                            source.Result.Marks.Add(new BoardMark { Curve = mark.Curve.DuplicateCurve(), Color = mark.Color, Source = mark.Source });
                    }
                    source.Result.Profile = DuplicateProfile(master.Profile);
                    reused++;
                }
                catch (Exception)
                {
                    if (source.Result != null) source.Result.Dispose();
                    source.Result = null;
                    try { source.Result = PrepareCancellable(source.Geometry, mm, requested, token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { source.Error = ex.Message; }
                }
            }
            return reused;
        }

        private static void Normalize(BoardSource source, double mm)
        {
            var brep = source.Geometry as Brep;
            var extrusion = source.Geometry as Extrusion;
            if (brep != null) source.Normalized = brep.DuplicateBrep();
            else if (extrusion != null) source.Normalized = extrusion.ToBrep();
            else if (source.Geometry is Surface) source.Normalized = ((Surface)source.Geometry).ToBrep();
            brep = source.Normalized;
            if (brep == null || !brep.IsValid) return;
            double tolerance = Part.Tolerance / mm;
            var vertices = brep.Vertices.Select(vertex => vertex.Location).ToArray();
            var points = vertices.Length == 0 ? new[] { brep.GetBoundingBox(true).Min } : vertices;
            var origin = points[0];
            var x = points.Select(point => point - origin).FirstOrDefault(v => v.Length > tolerance);
            var y = points.Select(point => point - origin)
                .FirstOrDefault(v => Vector3d.CrossProduct(x, v).Length > tolerance * Math.Max(tolerance, x.Length));
            var plane = y.Length > tolerance ? new Plane(origin, x, y) : new Plane(origin, Vector3d.ZAxis);
            if (!plane.IsValid) return;
            source.ToKey = Transform.PlaneToPlane(plane, Plane.WorldXY);
            source.FromKey = Transform.PlaneToPlane(Plane.WorldXY, plane);
            if (!brep.Transform(source.ToKey)) return;
            var box = brep.GetBoundingBox(true);
            if (!box.IsValid) return;
            var span = box.Diagonal;
            source.Key = string.Format(CultureInfo.InvariantCulture, "{0}/{1}/{2}/{3:F4}/{4:F4}/{5:F4}",
                brep.Faces.Count, brep.Edges.Count, brep.Trims.Count, span.X * mm, span.Y * mm, span.Z * mm);
        }

        private static bool SameBoard(Brep a, Brep b, double tolerance)
        {
            if (a.IsDuplicate(b, tolerance)) return true;
            if (a.IsSolid != b.IsSolid || a.Vertices.Count != b.Vertices.Count || a.Loops.Count != b.Loops.Count ||
                a.Faces.Count != b.Faces.Count || a.Edges.Count != b.Edges.Count || a.Trims.Count != b.Trims.Count)
                return false;
            for (int i = 0; i < a.Vertices.Count; i++)
                if (a.Vertices[i].Location.DistanceTo(b.Vertices[i].Location) > tolerance) return false;
            for (int i = 0; i < a.Edges.Count; i++)
                if (!SameNurbs(a.Edges[i], b.Edges[i], tolerance)) return false;
            for (int i = 0; i < a.Faces.Count; i++)
            {
                var x = a.Faces[i];
                var y = b.Faces[i];
                if (x.OrientationIsReversed != y.OrientationIsReversed || x.Loops.Count != y.Loops.Count) return false;
                Plane px, py;
                bool planar = x.TryGetPlane(out px, tolerance) && y.TryGetPlane(out py, tolerance) &&
                    px.Normal * py.Normal >= 1 - 1e-12 && Math.Abs(px.DistanceTo(py.Origin)) <= tolerance;
                if (!planar)
                    using (var sx = x.UnderlyingSurface().ToNurbsSurface())
                    using (var sy = y.UnderlyingSurface().ToNurbsSurface())
                        if (sx == null || sy == null || !SameSurface(sx, sy, tolerance)) return false;
                for (int j = 0; j < x.Loops.Count; j++)
                {
                    var lx = x.Loops[j];
                    var ly = y.Loops[j];
                    if (lx.LoopType != ly.LoopType || lx.Trims.Count != ly.Trims.Count) return false;
                    for (int k = 0; k < lx.Trims.Count; k++)
                    {
                        var tx = lx.Trims[k];
                        var ty = ly.Trims[k];
                        if (tx.TrimType != ty.TrimType || tx.IsReversed() != ty.IsReversed() ||
                            (tx.Edge == null ? -1 : tx.Edge.EdgeIndex) != (ty.Edge == null ? -1 : ty.Edge.EdgeIndex) ||
                            ((!planar || tx.Edge == null) && !SameNurbs(tx, ty, tolerance)))
                            return false;
                    }
                }
            }
            return true;
        }

        private static bool SameSurface(NurbsSurface a, NurbsSurface b, double tolerance)
        {
            var ap = a.Points;
            var bp = b.Points;
            if (a.IsRational != b.IsRational || a.Degree(0) != b.Degree(0) || a.Degree(1) != b.Degree(1) ||
                ap.CountU != bp.CountU || ap.CountV != bp.CountV ||
                !SameKnots(a.KnotsU, b.KnotsU, tolerance) || !SameKnots(a.KnotsV, b.KnotsV, tolerance))
                return false;
            for (int u = 0; u < ap.CountU; u++)
                for (int v = 0; v < ap.CountV; v++)
                {
                    var x = ap.GetControlPoint(u, v);
                    var y = bp.GetControlPoint(u, v);
                    if (x.Location.DistanceTo(y.Location) > tolerance || Math.Abs(x.Weight - y.Weight) > 1e-12)
                        return false;
                }
            return true;
        }

        private static bool SameKnots(Rhino.Geometry.Collections.NurbsSurfaceKnotList a,
            Rhino.Geometry.Collections.NurbsSurfaceKnotList b, double tolerance)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (Math.Abs(a[i] - b[i]) > tolerance) return false;
            return true;
        }

        private static bool SameNurbs(Curve a, Curve b, double tolerance)
        {
            using (var x = a.ToNurbsCurve())
            using (var y = b.ToNurbsCurve())
                return x != null && y != null && x.EpsilonEquals(y, tolerance);
        }

        private static Part DuplicateProfile(Part part)
        {
            return new Part { Loops = part.Loops.Select(loop => loop.DuplicateCurve()).ToArray(),
                Polygons = part.Polygons, Box = part.Box, AxisBox = part.AxisBox, Origin = part.Origin,
                OrthogonalAxis = part.OrthogonalAxis, Approximate = part.Approximate, Area = part.Area };
        }

        private static T Wait<T>(Task<T> task)
        {
            while (!task.IsCompleted)
            {
                RhinoApp.Wait();
                Thread.Sleep(15);
            }
            return task.GetAwaiter().GetResult();
        }

        private static void Reject(Guid id, string name, string error, ICollection<Guid> failed, List<string> rejected)
        {
            if (failed != null) failed.Add(id);
            if (rejected != null) rejected.Add((string.IsNullOrWhiteSpace(name) ? id.ToString() : name + " [" + id + "]") + "。 " + error);
        }

        internal static void Collect(RhinoObject obj, Transform transform, Guid root, double mm, double requested,
            List<FlatBoard> boards, List<string> rejected, List<string> markWarnings = null, RhinoObject[] siblings = null)
        {
            var block = obj as InstanceObject;
            if (block != null && block.InstanceDefinition != null)
            {
                var members = block.InstanceDefinition.GetObjects();
                foreach (var member in members)
                    Collect(member, transform * block.InstanceXform, root, mm, requested, boards, rejected, markWarnings, members);
                return;
            }
            if (!IsBoard(obj)) return;
            string name = obj.Name;
            using (var copy = obj.Geometry.Duplicate())
            {
                FlatBoard board = null;
                try
                {
                    if (!transform.IsIdentity && !copy.Transform(transform))
                        throw new InvalidOperationException("块实例变换失败。");
                    board = Prepare(copy, mm, requested);
                    board.Source = root;
                    board.Name = name;
                    AttachMarks(obj, siblings, transform, board, mm, markWarnings);
                    boards.Add(board);
                    board = null;
                }
                catch (InvalidOperationException ex) { rejected.Add((name ?? obj.Id.ToString()) + "。 " + ex.Message); }
                finally { if (board != null) board.Dispose(); }
            }
        }

        private static bool IsBoard(RhinoObject obj)
        {
            return obj.Geometry is Brep || obj.Geometry is Extrusion || obj.Geometry is Surface;
        }

        internal static bool IsGreen(Color color)
        {
            return color.G >= 128 && color.G > color.R + 40 && color.G > color.B + 40;
        }

        internal static RhinoObject[] Members(RhinoObject obj, RhinoObject[] siblings)
        {
            var groups = obj.Attributes.GetGroupList();
            if (groups == null || groups.Length == 0) return new RhinoObject[0];
            if (siblings == null)
            {
                var members = groups.SelectMany(g => obj.Document.Groups.GroupMembers(g) ?? new RhinoObject[0])
                    .Where(o => !o.Attributes.IsInstanceDefinitionObject).GroupBy(o => o.Id).Select(g => g.First()).ToArray();
                if (members.Length > 0) return members;
                // Rhino 7 headless documents may expose group indices without GroupMembers results.
                siblings = obj.Document.Objects.GetObjectList(ObjectType.AnyObject)
                    .Where(o => !o.Attributes.IsInstanceDefinitionObject).ToArray();
            }
            return siblings.Where(o => (o.Attributes.GetGroupList() ?? new int[0]).Intersect(groups).Any()).ToArray();
        }

        private static void AttachMarks(RhinoObject owner, RhinoObject[] siblings, Transform instance,
            FlatBoard board, double mm, List<string> warnings, CancellationToken token = default(CancellationToken))
        {
            int skipped = 0, bottomOnly = 0;
            var bendMarks = new List<BoardMark>();
            double gap = Part.Tolerance / mm;
            try
            {
                foreach (var obj in siblings ?? Members(owner, null))
                {
                    token.ThrowIfCancellationRequested();
                    var source = obj.Geometry as Curve;
                    if (source == null || MachiningCurves.IsAutoNumber(obj)) continue;
                    if (obj.Attributes.GetUserString(MachiningCurves.FlatLink) != null) continue;
                    var color = obj.Attributes.DrawColor(obj.Document);
                    var layer = obj.Document.Layers[obj.Attributes.LayerIndex];
                    if (!IsGreen(color) && (layer == null || (layer.Name != "压痕" && layer.Name != "折弯线")) &&
                        string.IsNullOrEmpty(obj.Attributes.GetUserString("WoodNest.MarkSource")))
                        continue;
                    var owners = Members(obj, siblings).Where(o => IsBoard(o) || o is InstanceObject).ToArray();
                    if (owners.Length == 0 && siblings != null)
                        owners = siblings.Where(o => IsBoard(o) || o is InstanceObject).ToArray();
                    if (!owners.Any(o => o.Id == owner.Id)) continue;
                    if (!board.SourceToFlat.HasValue)
                    {
                        if (board.BendSkin == null || owners.Length != 1) { skipped++; continue; }
                        using (var world = source.DuplicateCurve())
                        {
                            var mapped = (instance.IsIdentity || world.Transform(instance)) ? BentBoards.MapMark(board, world, gap) : null;
                            if (mapped == null) skipped++;
                            else bendMarks.Add(new BoardMark { Curve = mapped, Color = color, Source = obj.Id });
                        }
                        continue;
                    }
                    var curve = source.DuplicateCurve();
                    bool valid = curve.Transform(board.SourceToFlat.Value * instance) && curve.IsValid;
                    var b = curve.GetBoundingBox(true);
                    var a = board.Box;
                    bool top = Math.Abs(b.Min.Z - a.Max.Z) <= gap && Math.Abs(b.Max.Z - a.Max.Z) <= gap;
                    bool bottom = Math.Abs(b.Min.Z - a.Min.Z) <= gap && Math.Abs(b.Max.Z - a.Min.Z) <= gap;
                    if (!valid || !b.IsValid || (!top && !bottom) || b.Min.X < a.Min.X - gap || b.Min.Y < a.Min.Y - gap ||
                        b.Max.X > a.Max.X + gap || b.Max.Y > a.Max.Y + gap)
                    {
                        if (owners.Length == 1) skipped++;
                        curve.Dispose();
                        continue;
                    }
                    var sourceBox = source.GetBoundingBox(true);
                    if (owners.Any(o => o.Id != owner.Id && BoundsContain(o.Geometry, sourceBox, gap)))
                    {
                        skipped++;
                        curve.Dispose();
                        continue;
                    }
                    if (!top) bottomOnly++;
                    board.Marks.Add(new BoardMark { Curve = curve, Color = color, Source = obj.Id, Back = !top });
                }
                if (bendMarks.Count > 0) skipped += BentBoards.ApplyMarks(board, mm, bendMarks.ToArray(), token);
            }
            catch (TimeoutException error)
            {
                if (warnings != null) warnings.Add("零件 " + board.Source + " 的曲面压痕展开超时，已保留平铺结果。" + error.Message);
                skipped += bendMarks.Count;
            }
            catch (InvalidOperationException) { skipped += bendMarks.Count; }
            finally { foreach (var mark in bendMarks) mark.Curve.Dispose(); }
            if (skipped > 0 && warnings != null)
                warnings.Add("零件 " + board.Source +
                    " 有 " + skipped + " 条压痕未复制。请核对群组归属、是否在板面上，或是否需要曲面展开。");
            if (board.FeatureSide == 0 && bottomOnly > 0 && bottomOnly == board.Marks.Count)
            {
                // Rotate about the X axis through the flattened board center.
                var flip = Flip(board.Box);
                if (!board.Geometry.Transform(flip) || board.Marks.Any(m => !m.Curve.Transform(flip)))
                    throw new InvalidOperationException("无法让压痕面朝上。");
                board.Box = board.Geometry.GetBoundingBox(true);
                board.SourceToFlat = flip * board.SourceToFlat.Value;
                foreach (var mark in board.Marks) mark.Back = false;
                if (board.Profile != null)
                {
                    var profile = board.Profile;
                    var loops = profile.Loops.Select(loop => loop.DuplicateCurve()).ToArray();
                    var project = Transform.Identity;
                    project.M11 = -1;
                    project.M03 = profile.Origin.X;
                    project.M13 = flip.M13 * mm - profile.Origin.Y;
                    if (loops.Any(loop => !loop.Transform(project)))
                    {
                        foreach (var loop in loops) loop.Dispose();
                        throw new InvalidOperationException("无法翻转压痕面轮廓。");
                    }
                    board.Profile = Inventory.FromProfiles(profile.Number, loops);
                    foreach (var loop in profile.Loops) loop.Dispose();
                }
            }
        }

        private static Transform Flip(BoundingBox box)
        {
            var flip = Transform.Identity;
            flip.M11 = flip.M22 = -1;
            flip.M13 = box.Min.Y + box.Max.Y;
            flip.M23 = box.Min.Z + box.Max.Z;
            return flip;
        }

        private static bool BoundsContain(GeometryBase geometry, BoundingBox inner, double tolerance)
        {
            var outer = geometry.GetBoundingBox(true);
            if (!outer.IsValid) return false;
            outer.Inflate(tolerance);
            return outer.Contains(inner);
        }

        internal static Guid[] Write(RhinoDoc doc, IEnumerable<FlatBoard> boards, double mm, List<string> rejected = null,
            List<string> markWarnings = null, bool background = false)
        {
            return WriteBounded(doc, boards, mm, rejected, markWarnings, background, null, CancellationToken.None);
        }

        internal static Guid[] WriteBounded(RhinoDoc doc, IEnumerable<FlatBoard> boards, double mm,
            List<string> rejected, List<string> markWarnings, bool background, ICollection<Guid> failed,
            CancellationToken token)
        {
            return WriteCore(doc, boards, mm, rejected, markWarnings, background, failed, token, false);
        }

        internal static Guid[] WriteLinked(RhinoDoc doc, IEnumerable<FlatBoard> boards, double mm,
            List<string> rejected, List<string> markWarnings, bool background, ICollection<Guid> failed,
            CancellationToken token)
        {
            return WriteCore(doc, boards, mm, rejected, markWarnings, background, failed, token, true);
        }

        private static Guid[] WriteCore(RhinoDoc doc, IEnumerable<FlatBoard> boards, double mm,
            List<string> rejected, List<string> markWarnings, bool background, ICollection<Guid> failed,
            CancellationToken token, bool linked)
        {
            MachiningCurves.RequireUiThread();
            const int width = FrameWidth, height = FrameHeight;
            const double gap = 5;
            string batch = "WoodNestFlatten_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var existing = doc.Objects.BoundingBox;
            var origin = existing.IsValid ? new Point3d(existing.Max.X + 30 / mm, existing.Min.Y, 0) : Point3d.Origin;
            var toMm = Transform.Scale(Point3d.Origin, mm);
            var toModel = Transform.Scale(Point3d.Origin, 1 / mm);
            var layers = new List<int>();
            var objects = new List<Guid>();
            var guides = new List<Guid>();
            var groups = new List<int>();
            var linkedSources = new HashSet<Guid>();
            int guideLayer = -1, marksLayer = -1, sheetNumber = 0;
            var stocks = boards.GroupBy(b => b.Thickness).OrderBy(g => g.Key).ToArray();
            long profileMilliseconds = 0;
            Func<Layout[]> plan = () => stocks.Select(stock =>
            {
                var profiling = Stopwatch.StartNew();
                token.ThrowIfCancellationRequested();
                var pieces = stock.ToArray();
                var parts = new List<Part>();
                for (int i = 0; i < pieces.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var piece = pieces[i];
                    try
                    {
                        if (piece.Profile == null) piece.Profile = Inventory.ReadPart(piece.Geometry, mm, i + 1);
                        piece.Profile.Number = i + 1;
                        parts.Add(piece.Profile);
                    }
                    catch (Exception ex) { Reject(piece.Source, piece.Name, ex.Message, failed, rejected); }
                }
                var batchParts = parts.ToArray();
                Inventory.AssignTypes(batchParts);
                profileMilliseconds += profiling.ElapsedMilliseconds;
                return background ? Wait(Task.Run(() => Nesting.ArrangeBounded(batchParts, width, height, gap, token))) :
                    Nesting.ArrangeBounded(batchParts, width, height, gap, token);
            }).ToArray();
            if (background) RhinoApp.WriteLine("按板厚整理木板并计算正交摆放…");
            Layout[] plans = plan();
            if (background) RhinoApp.WriteLine(string.Format("WoodNest 分板耗时：准备轮廓 {0} ms，搜索总计 {1} ms（OpenNest 进程 {2} ms，精确复核 {3} ms）。",
                profileMilliseconds, plans.Sum(p => p.SearchMilliseconds), plans.Sum(p => p.NativeMilliseconds),
                plans.Sum(p => p.VerificationMilliseconds)));
            var writing = Stopwatch.StartNew();
            bool redraw = doc.Views.RedrawEnabled;
            try
            {
                doc.Views.RedrawEnabled = false;
                for (int index = 0; index < stocks.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var stock = stocks[index];
                    var pieces = stock.ToArray();
                    var layout = plans[index];
                    foreach (var part in layout.Unplaced)
                    {
                        var piece = pieces[part.Number - 1];
                        Reject(piece.Source, piece.Name, part.SearchIssue ?? "无法排入 " + FrameSize + "。", failed, rejected);
                    }
                    if (layout.Sheets == 0) continue;

                    string thickness = stock.Key.ToString("0.###", CultureInfo.InvariantCulture);
                    string suffix = stock.Key == 0 ? "中面" : thickness + "mm";
                    string stockLayer = batch + "_" + suffix;
                    int layer = AddLayer(doc, stockLayer, layers);
                    if (guideLayer < 0) guideLayer = MachiningCurves.AddLayer(doc, batch + "_板框与标注", Color.Cyan, layers);
                    for (int sheet = 0; sheet < layout.Sheets; sheet++)
                    {
                        int panel = ++sheetNumber;
                        var corner = origin + new Vector3d((panel - 1) % 4 * (width + 30) / mm,
                            (panel - 1) / 4 * (height + 35) / mm, 0);
                        var plane = new Plane(corner, Vector3d.ZAxis);
                        string panelId = panel.ToString(CultureInfo.InvariantCulture);
                        string label = stock.Key == 0 ? "中面（厚度未知）" :
                            "厚 " + thickness + " mm" + (stock.Key < 2 ? "（薄板）" : "");
                        var frameAttributes = new ObjectAttributes { LayerIndex = guideLayer, Name = "板框 " + panelId };
                        frameAttributes.SetUserString("WoodNest.Panel", panelId);
                        using (var frame = new Rectangle3d(plane, width / mm, height / mm).ToNurbsCurve())
                            Track(doc.Objects.AddCurve(frame, frameAttributes), guides);
                        plane.Origin = corner + new Vector3d(0, (height + 7) / mm, 0);
                        var textAttributes = new ObjectAttributes { LayerIndex = guideLayer, Name = "板厚标注 " + panelId,
                            ColorSource = ObjectColorSource.ColorFromObject, ObjectColor = Color.Yellow };
                        textAttributes.SetUserString("WoodNest.Panel", panelId);
                        Track(doc.Objects.AddText("第 " + panelId + " 板  ·  " + label, plane, 8 / mm,
                            "Microsoft YaHei", false, false, TextJustification.BottomLeft, textAttributes), guides);

                        var position = Transform.Translation(corner - Point3d.Origin) * toModel;
                        foreach (var placement in layout.OnSheet(sheet))
                        {
                            token.ThrowIfCancellationRequested();
                            var board = pieces[placement.Part.Number - 1];
                            var start = placement.Part.Origin;
                            var normalize = Transform.Translation(-start.X, -start.Y, 0);
                            int firstObject = objects.Count, firstGuide = guides.Count;
                            try
                            {
                                using (var copy = board.Geometry.Duplicate())
                                {
                                    var move = position * placement.Transform * normalize * toMm;
                                    if (!copy.Transform(move))
                                        throw new InvalidOperationException("铺平件定位失败。");
                                    var bounds = copy.GetBoundingBox(true);
                                    double tolerance = Part.Tolerance;
                                    if (!bounds.IsValid || Math.Abs(bounds.Min.Z * mm) > tolerance ||
                                        (bounds.Min.X - corner.X) * mm < Nesting.Left - tolerance ||
                                        (bounds.Min.Y - corner.Y) * mm < Nesting.Bottom - tolerance ||
                                        (bounds.Max.X - corner.X) * mm > width - Nesting.Left + tolerance ||
                                        (bounds.Max.Y - corner.Y) * mm > height - Nesting.Bottom + tolerance)
                                        throw new InvalidOperationException("铺平实体超出板框可用范围。");
                                    var attributes = new ObjectAttributes { LayerIndex = layer,
                                        Name = string.IsNullOrWhiteSpace(board.Name) ? "木板 " + (objects.Count + 1) : board.Name };
                                    if (stock.Key > 0) attributes.SetUserString("WoodNest.ThicknessMm", thickness);
                                    attributes.SetUserString("WoodNest.Source", board.Source.ToString());
                                    attributes.SetUserString("WoodNest.Panel", panelId);
                                    var members = new List<Guid>();
                                    Guid boardId;
                                    string key = linked ? Guid.NewGuid().ToString("N") : null;
                                    if (linked)
                                    {
                                        attributes.SetUserString(MachiningCurves.PartKey, key);
                                        attributes.SetUserString(MachiningCurves.FlatLink, "1");
                                        attributes.SetUserString(MachiningCurves.Stage, MachiningCurves.Flat);
                                        Transform inverse;
                                        MachiningCurves.SaveTransform(attributes, board.SourceToFlat.HasValue &&
                                            (move * board.SourceToFlat.Value).TryGetInverse(out inverse) ? inverse : (Transform?)null);
                                        members.Add(board.Source);
                                    }
                                    boardId = doc.Objects.Add(copy, attributes);
                                    Track(boardId, objects);
                                    members.Add(boardId);
                                    if (board.Marks.Count > 0 && marksLayer < 0)
                                        marksLayer = linked ? MachiningCurves.AddLayer(doc, batch + "_01_雕刻划线", Color.Lime, layers) :
                                            AddLayer(doc, batch + "_压痕", layers);
                                    foreach (var mark in board.Marks)
                                        using (var curve = mark.Curve.DuplicateCurve())
                                        {
                                            if (!curve.Transform(move) || !curve.IsValid)
                                                throw new InvalidOperationException("压痕定位失败。");
                                            var boundsMark = curve.GetBoundingBox(true);
                                            if ((boundsMark.Min.X - corner.X) * mm < -tolerance ||
                                                (boundsMark.Min.Y - corner.Y) * mm < -tolerance ||
                                                (boundsMark.Max.X - corner.X) * mm > width + tolerance ||
                                                (boundsMark.Max.Y - corner.Y) * mm > height + tolerance)
                                            {
                                                if (markWarnings != null) markWarnings.Add("压痕 " + mark.Source + " 超出板框，未复制。");
                                                continue;
                                            }
                                            var marking = new ObjectAttributes { Name = "压痕", LayerIndex = marksLayer,
                                                ColorSource = linked ? ObjectColorSource.ColorFromLayer : ObjectColorSource.ColorFromObject,
                                                ObjectColor = mark.Color };
                                            marking.SetUserString("WoodNest.MarkSource", mark.Source.ToString());
                                            marking.SetUserString("WoodNest.MarkOwner", boardId.ToString());
                                            marking.SetUserString("WoodNest.Panel", panelId);
                                            if (linked)
                                            {
                                                marking.SetUserString(MachiningCurves.FlatLink, "1");
                                                marking.SetUserString(MachiningCurves.CutRole, MachiningCurves.Engraving);
                                                marking.SetUserString(MachiningCurves.PartKey, key);
                                                if (mark.Back) marking.SetUserString("WoodNest.MarkSide", "back");
                                                marking.SetUserString(MachiningCurves.Stage, MachiningCurves.Flat);
                                            }
                                            var id = doc.Objects.AddCurve(curve, marking);
                                            Track(id, guides);
                                            members.Add(id);
                                        }
                                    if (members.Count <= 1) continue;
                                    int group = linked ? doc.Groups.Add("WoodNestFlattenLink_" + Guid.NewGuid().ToString("N"), members) :
                                        doc.Groups.Add(members);
                                    if (group < 0) throw new InvalidOperationException("铺平件与压痕编组失败。");
                                    try { if (linked) MachiningCurves.JoinGroup(doc, group, members.Where(id => id != board.Source)); }
                                    catch { doc.Groups.Delete(group); throw; }
                                    if (linked && members.Any(id =>
                                    {
                                        var member = doc.Objects.FindId(id);
                                        return member == null || !(member.Attributes.GetGroupList() ?? new int[0]).Contains(group);
                                    }))
                                    {
                                        doc.Groups.Delete(group);
                                        throw new InvalidOperationException("原件与所有刀线未能编入同组。");
                                    }
                                    groups.Add(group);
                                    if (linked) linkedSources.Add(board.Source);
                                }
                            }
                            catch (Exception ex)
                            {
                                RollbackObjects(doc, objects, firstObject);
                                RollbackObjects(doc, guides, firstGuide);
                                Reject(board.Source, board.Name, ex.Message, failed, rejected);
                            }
                        }
                    }
                }
                if (linked)
                {
                    var latest = new HashSet<int>(groups);
                    foreach (var source in linkedSources)
                    {
                        var obj = doc.Objects.FindId(source);
                        if (obj == null) continue;
                        using (var attributes = obj.Attributes.Duplicate())
                        {
                            var oldGroups = (attributes.GetGroupList() ?? new int[0]).Where(g => !latest.Contains(g) &&
                                (doc.Groups.GroupName(g) ?? "").StartsWith("WoodNestFlattenLink_", StringComparison.Ordinal)).ToArray();
                            foreach (int group in oldGroups) attributes.RemoveFromGroup(group);
                            if (oldGroups.Length > 0) doc.Objects.ModifyAttributes(source, attributes, true);
                        }
                    }
                }
                if (background) RhinoApp.WriteLine("WoodNest 写入耗时：{0} ms。", writing.ElapsedMilliseconds);
                return objects.ToArray();
            }
            catch
            {
                foreach (int group in groups) doc.Groups.Delete(group);
                foreach (var id in objects.Concat(guides)) doc.Objects.Delete(id, true);
                foreach (int layer in layers) doc.Layers.Delete(layer, true);
                throw;
            }
            finally
            {
                doc.Views.RedrawEnabled = redraw;
                if (redraw) doc.Views.Redraw();
            }
        }

        internal static void ShowOmissions(RhinoDoc doc, RhinoObject[] input, Guid[] written, ICollection<Guid> failed)
        {
            var completed = new HashSet<Guid>();
            foreach (Guid id in written)
            {
                var result = doc.Objects.FindId(id);
                Guid source;
                if (result != null && Guid.TryParse(result.Attributes.GetUserString("WoodNest.Source"), out source)) completed.Add(source);
            }
            var originals = input.Where(obj => IsBoard(obj) || obj is InstanceObject).Select(obj => obj.Id).Distinct().ToArray();
            var omitted = originals.Where(id => !completed.Contains(id) || failed.Contains(id)).ToArray();
            foreach (Guid id in originals)
            {
                bool missed = !completed.Contains(id) || failed.Contains(id);
                var obj = doc.Objects.FindId(id);
                if (obj == null) continue;
                using (var attrs = obj.Attributes.Duplicate())
                {
                    const string savedColor = "WoodNest.OmissionColor", savedSource = "WoodNest.OmissionColorSource";
                    string old = attrs.GetUserString(savedColor);
                    if (missed)
                    {
                        if (old == null)
                        {
                            attrs.SetUserString(savedColor, attrs.ObjectColor.ToArgb().ToString(CultureInfo.InvariantCulture));
                            attrs.SetUserString(savedSource, ((int)attrs.ColorSource).ToString(CultureInfo.InvariantCulture));
                        }
                        attrs.ColorSource = ObjectColorSource.ColorFromObject;
                        attrs.ObjectColor = Color.Red;
                    }
                    else if (old != null)
                    {
                        int color, source;
                        if (attrs.ColorSource == ObjectColorSource.ColorFromObject && attrs.ObjectColor.ToArgb() == Color.Red.ToArgb() &&
                            int.TryParse(old, out color) && int.TryParse(attrs.GetUserString(savedSource), out source))
                        {
                            attrs.ColorSource = (ObjectColorSource)source;
                            attrs.ObjectColor = Color.FromArgb(color);
                        }
                        attrs.SetUserString(savedColor, null);
                        attrs.SetUserString(savedSource, null);
                    }
                    else continue;
                    if (!doc.Objects.ModifyAttributes(id, attrs, true))
                        RhinoApp.WriteLine("无法修改对象 {0} 的颜色，已用视口标记提示。", id);
                }
            }
            RejectedParts.Show(doc, failed.Concat(omitted).Distinct().Select(doc.Objects.FindId).Where(obj => obj != null));
            RhinoApp.WriteLine("共处理 {0} 个，遗漏 {1} 个（已标红）", originals.Length, omitted.Length);
        }

        private static void RollbackObjects(RhinoDoc doc, List<Guid> ids, int start)
        {
            for (int i = start; i < ids.Count; i++) doc.Objects.Delete(ids[i], true);
            ids.RemoveRange(start, ids.Count - start);
        }

        private static int AddLayer(RhinoDoc doc, string name, List<int> layers)
        {
            int layer = doc.Layers.Add(new Layer { Name = name });
            if (layer < 0) throw new InvalidOperationException("无法创建铺平图层。");
            layers.Add(layer);
            return layer;
        }

        private static void Track(Guid id, List<Guid> ids)
        {
            if (id == Guid.Empty) throw new InvalidOperationException("铺平件、板框或板厚标注写入失败。");
            ids.Add(id);
        }
    }
}
