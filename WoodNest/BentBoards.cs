using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using Rhino.Geometry;

namespace WoodNest
{
    internal static class BentBoards
    {
        internal static FlatBoard FromSolid(Brep brep, double mm, double requested, CancellationToken token)
        {
            double tol = Part.Tolerance / mm;
            var cylinders = new List<Tuple<BrepFace, Cylinder>>();
            foreach (BrepFace face in brep.Faces)
            {
                token.ThrowIfCancellationRequested();
                Cylinder cylinder;
                if (face.TryGetCylinder(out cylinder, tol)) cylinders.Add(Tuple.Create(face, cylinder));
            }
            if (cylinders.Count > 32) throw Unsupported();
            foreach (var outer in cylinders.OrderByDescending(f => f.Item2.Radius))
                foreach (var inner in cylinders.Where(f => f.Item2.Radius < outer.Item2.Radius))
                {
                    token.ThrowIfCancellationRequested();
                    Cylinder a = outer.Item2, b = inner.Item2;
                    double thickness = a.Radius - b.Radius;
                    double stock = FlatBoards.StockThickness(thickness * mm, requested);
                    if (stock == 0 || b.Radius <= tol ||
                        Vector3d.CrossProduct(a.Axis, b.Axis).Length > 1e-8 ||
                        Vector3d.CrossProduct(b.Center - a.Center, a.Axis).Length > tol) continue;

                    // Scaling only radial coordinates preserves axial dimensions and places both skins on the middle radius.
                    double mid = (a.Radius + b.Radius) / 2;
                    var axis = new Plane(a.Center, a.Axis);
                    var upperMap = Transform.Scale(axis, mid / a.Radius, mid / a.Radius, 1);
                    var lowerMap = Transform.Scale(axis, mid / b.Radius, mid / b.Radius, 1);
                    using (var skin = outer.Item1.DuplicateFace(false))
                    using (var opposite = inner.Item1.DuplicateFace(false))
                    {
                        if (!skin.Transform(upperMap) || !opposite.Transform(lowerMap) ||
                            !MatchingLoops(skin.Faces[0], opposite.Faces[0], tol)) continue;
                        using (var area = AreaMassProperties.Compute(skin))
                        using (var volume = VolumeMassProperties.Compute(brep))
                            if (area == null || volume == null ||
                                Math.Abs(Math.Abs(volume.Volume) - area.Area * thickness) > area.Area * tol) continue;
                        return Unfold(skin, mm, stock, thickness, new[] { upperMap, lowerMap, Transform.Identity }, new BoardMark[0], token);
                    }
                }
            throw Unsupported();
        }

        internal static FlatBoard FromMidSurface(Brep brep, double mm, double requested, CancellationToken token)
        {
            if (requested != 0)
                throw new InvalidOperationException("展开基准面没有可测板厚，请用 Auto。");
            return Unfold(brep, mm, 0, 0, new[] { Transform.Identity }, new BoardMark[0], token);
        }

        private static bool MatchingLoops(BrepFace a, BrepFace b, double tol)
        {
            if (a.Loops.Count != b.Loops.Count) return false;
            var unmatched = b.Loops.ToList();
            foreach (var loop in a.Loops)
                using (var curve = loop.To3dCurve())
                {
                    int match = unmatched.FindIndex(other =>
                    {
                        if (other.LoopType != loop.LoopType) return false;
                        using (var candidate = other.To3dCurve()) return BoardSections.Same(curve, candidate, tol);
                    });
                    if (match < 0) return false;
                    unmatched.RemoveAt(match);
                }
            return true;
        }

        internal static Curve MapMark(FlatBoard board, Curve source, double tolerance)
        {
            foreach (var transform in board.BendMarkMaps)
            {
                var copy = source.ToNurbsCurve();
                if (copy != null && copy.Transform(transform) && Enumerable.Range(0, 25).All(i =>
                {
                    Point3d point = copy.PointAtNormalizedLength(i / 24.0);
                    Point3d nearest = board.BendSkin.ClosestPoint(point);
                    return nearest.IsValid && nearest.DistanceTo(point) <= tolerance;
                })) return copy;
                if (copy != null) copy.Dispose();
            }
            return null;
        }

        internal static int ApplyMarks(FlatBoard board, double mm, BoardMark[] marks, CancellationToken token)
        {
            using (var result = Unfold(board.BendSkin, mm, board.Thickness, board.Box.Diagonal.Z, board.BendMarkMaps, marks, token))
            {
                int skipped = 0;
                foreach (var mark in marks)
                {
                    var pieces = result.Marks.Where(m => m.Source == mark.Source).ToArray();
                    if (pieces.Length > 0 && Math.Abs(pieces.Sum(p => p.Curve.GetLength()) - mark.Curve.GetLength()) <=
                        Part.Tolerance / mm * pieces.Length) continue;
                    foreach (var piece in pieces) { result.Marks.Remove(piece); piece.Curve.Dispose(); }
                    skipped++;
                }
                var profile = Inventory.ReadPart(result.Geometry, mm, 0);
                var replacement = result.Geometry.Duplicate();
                if (board.Profile != null) foreach (var loop in board.Profile.Loops) loop.Dispose();
                board.Profile = profile;
                board.Geometry.Dispose();
                board.Geometry = replacement;
                board.Box = result.Box;
                foreach (var mark in board.Marks) mark.Curve.Dispose();
                board.Marks.Clear();
                board.Marks.AddRange(result.Marks);
                result.Marks.Clear();
                return skipped;
            }
        }

        private static FlatBoard Unfold(Brep skin, double mm, double stock, double thickness, Transform[] maps, BoardMark[] marks,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            double tol = Part.Tolerance / mm;
            if (!MachiningCurves.IsGeometrySafe(skin, tol, true)) throw Unsupported();
            if (skin.Faces.Count > 128 || skin.Trims.Any(t => t.TrimType == BrepTrimType.Seam) ||
                skin.Edges.Any(e => e.Valence == EdgeAdjacency.NonManifold) ||
                skin.Faces.Any(f => !f.IsPlanar(tol) && !f.IsCylinder(tol) && !f.IsCone(tol)) || !Connected(skin))
                throw Unsupported();

            var following = new List<BoardMark>(marks);
            foreach (var edge in skin.Edges)
            {
                int[] adjacent = edge.AdjacentFaces();
                if (adjacent.Length != 2 || adjacent[0] == adjacent[1]) continue;
                bool first = skin.Faces[adjacent[0]].IsPlanar(tol), second = skin.Faces[adjacent[1]].IsPlanar(tol);
                if (first != second || !edge.IsSmoothManifoldEdge(Math.PI / 180))
                    following.Add(new BoardMark { Curve = edge, Color = Color.Lime });
            }
            if (following.Any(mark => !MachiningCurves.IsGeometrySafe(mark.Curve, tol)))
                throw new InvalidOperationException("随件曲线退化或坐标无效。");
            using (var output = NativeWorker.Run("unroll",
                path => NativeWorker.SaveUnroll(path, skin, following.Select(mark => mark.Curve), tol),
                NativeWorker.LoadUnroll, 2000, token))
            {
                token.ThrowIfCancellationRequested();
                var unfolded = output.Faces.ToArray();
                Brep[] joined = null;
                try
                {
                    if (unfolded.Length == 0) throw Unsupported();
                    if (unfolded.Length > 1) joined = Brep.JoinBreps(unfolded, tol);
                    var results = joined ?? unfolded;
                    if (results.Length != 1 || !Connected(results[0]))
                        throw new InvalidOperationException("展开后面片拓扑不一致或已分离。");
                    var flat = results[0];
                    double border = Perimeter(skin);
                    if (Math.Abs(Perimeter(flat) - border) > tol * Math.Max(1, skin.Edges.Count))
                        throw new InvalidOperationException("折弯展开后的轮廓长度超出公差。");

                    Plane plane;
                    if (!flat.Faces[0].TryGetPlane(out plane, tol)) throw Unsupported();
                    var move = Transform.PlaneToPlane(plane, Plane.WorldXY);
                    if (!flat.Transform(move) || flat.GetBoundingBox(true).Diagonal.Z > tol) throw Unsupported();
                    var raw = flat.DuplicateNakedEdgeCurves(true, true);
                    Curve[] loops = null;
                    Brep[] sheets = null;
                    try
                    {
                        loops = Curve.JoinCurves(raw, tol);
                        if (loops.Length == 0 || loops.Any(loop => !loop.IsClosed) || loops.Length != BoundaryCount(skin, tol))
                            throw Unsupported();
                        sheets = Brep.CreatePlanarBreps(loops, tol);
                        if (sheets == null || sheets.Length != 1 || !sheets[0].IsValid) throw Unsupported();
                        using (var before = AreaMassProperties.Compute(skin))
                        using (var after = AreaMassProperties.Compute(sheets[0]))
                            if (before == null || after == null || Math.Abs(after.Area - before.Area) > border * tol ||
                                sheets[0].Faces[0].Loops.Count != loops.Length)
                                throw new InvalidOperationException("展开后面积、孔槽数量或片面重叠检查失败。");

                        Brep geometry;
                        if (thickness > 0)
                            using (var path = new LineCurve(Point3d.Origin, new Point3d(0, 0, thickness)))
                                geometry = sheets[0].Faces[0].CreateExtrusion(path, true);
                        else geometry = sheets[0].DuplicateBrep();
                        if (geometry == null) throw Unsupported();
                        var board = new FlatBoard { Geometry = geometry, Thickness = stock, BendMarkMaps = maps };
                        try
                        {
                            if (!geometry.IsValid || (thickness > 0 && !geometry.IsSolid)) throw Unsupported();
                            board.Box = geometry.GetBoundingBox(true);
                            board.BendSkin = skin.DuplicateBrep();
                            foreach (var mapped in output.Marks)
                            {
                                int index = mapped.Item1;
                                if (index < 0 || index >= following.Count) continue;
                                var mark = following[index];
                                var copy = mapped.Item2.DuplicateCurve();
                                if (copy.Transform(move) && copy.Translate(0, 0, board.Box.Max.Z) && copy.IsValid &&
                                    !board.Marks.Any(m => m.Source == mark.Source && BoardSections.Same(m.Curve, copy, tol)))
                                    board.Marks.Add(new BoardMark { Curve = copy, Source = mark.Source, Color = mark.Color });
                                else copy.Dispose();
                            }
                            return board;
                        }
                        catch { board.Dispose(); throw; }
                    }
                    finally
                    {
                        foreach (var curve in raw) curve.Dispose();
                        if (loops != null) foreach (var curve in loops) curve.Dispose();
                        if (sheets != null) foreach (var sheet in sheets) sheet.Dispose();
                    }
                }
                finally
                {
                    if (joined != null) foreach (var face in joined) face.Dispose();
                }
            }
        }

        private static double Perimeter(Brep skin)
        {
            return skin.Edges.Where(edge => edge.Valence == EdgeAdjacency.Naked).Sum(edge => edge.GetLength());
        }

        private static bool Connected(Brep skin)
        {
            if (skin.Faces.Count == 0) return false;
            var seen = new HashSet<int> { 0 };
            var pending = new Queue<int>();
            pending.Enqueue(0);
            while (pending.Count > 0)
                foreach (int peer in skin.Faces[pending.Dequeue()].AdjacentFaces())
                    if (seen.Add(peer)) pending.Enqueue(peer);
            return seen.Count == skin.Faces.Count;
        }

        private static int BoundaryCount(Brep skin, double tolerance)
        {
            var edges = skin.DuplicateNakedEdgeCurves(true, true);
            var loops = Curve.JoinCurves(edges, tolerance);
            try { return loops.All(loop => loop.IsClosed) ? loops.Length : -1; }
            finally { foreach (var curve in edges.Concat(loops)) curve.Dispose(); }
        }

        private static InvalidOperationException Unsupported()
        {
            return new InvalidOperationException("无法确认可展基准面或成对等厚的圆柱内外面。请核对接缝以及孔槽是否贯穿。");
        }
    }
}
