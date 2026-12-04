using System;
using System.Collections.Generic;
using System.IO;
using Rhino;
using Rhino.Geometry;

namespace WoodNest
{
    // Normalize each machining contour independently. Never join across node gaps.
    internal static class LaserCurves
    {
        // AppendSegment preserves native primitives without automatic endpoint adjustment.
        internal static Curve ForModel(Curve source, double tolerance, double mmToModel)
        {
            var pieces = Prepare(source, tolerance, mmToModel);
            try
            {
                if (pieces.Count == 1) return pieces[0].DuplicateCurve();
                var joined = new PolyCurve();
                bool appended = true;
                foreach (var piece in pieces) appended &= joined.AppendSegment(piece);
                if (!appended || !joined.IsValid || joined.IsClosed != source.IsClosed)
                {
                    joined.Dispose();
                    throw new InvalidDataException("原生线弧重建未得到单一等闭合轮廓；源线保留。");
                }
                return joined;
            }
            finally { foreach (var piece in pieces) piece.Dispose(); }
        }

        internal static List<Curve> Prepare(Curve source, double modelTolerance, double mmToModel)
        {
            double tolerance = Math.Min(modelTolerance, .001 * mmToModel);
            double exact = 1e-9 * mmToModel, minimum = .001 * mmToModel;
            if (source == null || !source.IsValid || tolerance <= 0 || mmToModel <= 0)
                throw new InvalidDataException("加工曲线或长度单位无效。");
            var result = new List<Curve>();
            using (var flat = source.DuplicateCurve())
            {
                var box = flat.GetBoundingBox(true);
                if (!box.IsValid || box.Max.Z - box.Min.Z > tolerance)
                    throw new InvalidDataException("曲线并非平行于世界XY；请先铺平，未强行投影倾斜轮廓。");
                if (!flat.Transform(Transform.PlanarProjection(Plane.WorldXY)) || !flat.IsValid)
                    throw new InvalidDataException("二维投影失败。");
                // A whole sub-threshold object may be omitted, as requested.
                if (flat.GetLength() < minimum) return result;
                using (var cleaned = flat.DuplicateCurve())
                {
                    cleaned.RemoveShortSegments(minimum);
                    try
                    {
                        bool certified = !HasShortSegments(flat, minimum);
                        if (certified) AppendVerified(flat, result, tolerance, exact, minimum, 0);
                        else if (!AppendAnalytic(flat, result, exact, minimum))
                            using (var simple = cleaned.Simplify(CurveSimplifyOptions.All, tolerance / 4, 1e-6))
                                Append(simple ?? cleaned, result, tolerance, exact, minimum, 0);
                        using (var joined = new PolyCurve())
                        {
                            foreach (var piece in result)
                            {
                                if (!piece.IsValid || piece.GetLength() < minimum || !joined.AppendSegment(piece))
                                    throw new InvalidDataException("无法安全清除短于0.001mm的内部碎段；已保留源线。");
                                using (var nc = piece.ToNurbsCurve())
                                    for (int i = 0; i < nc.Points.Count; i++)
                                        if (nc.Points[i].Location.Z != 0)
                                            throw new InvalidDataException("输出控制点未严格归零。");
                            }
                            if (!joined.IsValid || joined.IsClosed != flat.IsClosed ||
                                (!flat.IsClosed && (joined.PointAtStart.DistanceTo(flat.PointAtStart) > exact ||
                                joined.PointAtEnd.DistanceTo(flat.PointAtEnd) > exact)))
                                throw new InvalidDataException("规范化会改变闭合性或节点断口端点；已停止导出。");
                            // Rhino 7.4 reports false maxima on some identical closed
                            // composite curves. Verify those with an arc-length bound,
                            // never accept a fixed set of samples or relax tolerance.
                            if (!certified)
                            {
                                double max, a, b, min, c, d;
                                bool measured = Curve.GetDistancesBetweenCurves(flat, joined, tolerance / 10,
                                    out max, out a, out b, out min, out c, out d);
                                if ((!measured || max > tolerance) && !SameAnalytic(flat, result, Math.Min(exact, tolerance / 100)) &&
                                    !WithinBound(flat, joined, tolerance))
                                    throw new InvalidDataException("线弧偏差无法证明在模型公差及0.001mm上限内；已停止导出。");
                            }
                        }
                        return result;
                    }
                    catch { foreach (var piece in result) piece.Dispose(); throw; }
                }
            }
        }

        private static Point3d XY(Point3d p) { return new Point3d(p.X, p.Y, 0); }

        private static bool HasShortSegments(Curve curve, double minimum)
        {
            var parts = curve.DuplicateSegments();
            try { foreach (var part in parts) if (part.GetLength() < minimum) return true; return false; }
            finally { foreach (var part in parts) part.Dispose(); }
        }

        private static void AppendVerified(Curve source, List<Curve> output, double tolerance, double exact, double minimum, int depth)
        {
            if (depth > 12) throw new InvalidDataException("线弧校验分段超限。");
            if (source is PolyCurve)
            {
                var parts = source.DuplicateSegments();
                try { foreach (var part in parts) AppendVerified(part, output, tolerance, exact, minimum, depth + 1); }
                finally { foreach (var part in parts) part.Dispose(); }
                return;
            }
            int start = output.Count;
            using (var simple = source.Simplify(CurveSimplifyOptions.All, tolerance / 4, 1e-6))
                Append(simple ?? source, output, tolerance, exact, minimum, depth);
            var pieces = output.GetRange(start, output.Count - start);
            if (SameAnalytic(source, pieces, exact)) return;
            using (var joined = new PolyCurve())
            {
                for (int i = 0; i < pieces.Count; i++)
                    if (!joined.AppendSegment(pieces[i])) throw new InvalidDataException(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "线弧分段无法连接；源段长{0:G8}，第{1}/{2}段，段有效={3}，接缝={4:G8}，源闭合={5}，段闭合={6}，累计闭合={7}，段长={8:G8}（模型单位）。",
                        source.GetLength(), i + 1, pieces.Count, pieces[i].IsValid,
                        i == 0 ? 0 : pieces[i - 1].PointAtEnd.DistanceTo(pieces[i].PointAtStart),
                        source.IsClosed, pieces[i].IsClosed, joined.IsClosed, pieces[i].GetLength()));
                double max, a, b, min, c, d;
                bool measured = Curve.GetDistancesBetweenCurves(source, joined, tolerance / 10,
                    out max, out a, out b, out min, out c, out d);
                if ((!measured || max > tolerance) && !WithinBound(source, joined, tolerance))
                    throw new InvalidDataException("对应曲线段的线弧偏差超限或无法证明，已保留源线。");
            }
        }

        private static bool AppendAnalytic(Curve source, List<Curve> output, double exact, double minimum, int depth = 0)
        {
            try
            {
                Append(source, output, exact, exact, minimum, depth, false);
                foreach (var piece in output)
                    if (piece.GetLength() < minimum) throw new InvalidDataException("解析轮廓含退化短段。");
                return output.Count > 0;
            }
            catch (InvalidDataException)
            {
                foreach (var piece in output) piece.Dispose();
                output.Clear();
                return false;
            }
        }

        // Exact native primitives prove equivalence without relying on a whole-
        // curve closest-point search or exhausting a length-bound subdivision.
        internal static bool SameAnalytic(Curve source, List<Curve> result, double exact)
        {
            var pieces = new List<Curve>();
            try
            {
                Append(source, pieces, exact, exact, 0, 0, false);
                if (pieces.Count != result.Count) return false;
                for (int i = 0; i < pieces.Count; i++)
                    if (!Duplicate(pieces[i], result[i], exact)) return false;
                return true;
            }
            catch (InvalidDataException) { return false; }
            finally { foreach (var piece in pieces) piece.Dispose(); }
        }

        private struct Span { internal double A, B, Start, End; }
        internal static bool WithinBound(Curve a, Curve b, double tolerance)
        {
            return DirectedBound(a, b, tolerance) && DirectedBound(b, a, tolerance);
        }
        private static double Distance(Curve from, Curve to, double parameter)
        {
            var point = from.PointAt(parameter); double t;
            return to.ClosestPoint(point, out t) ? point.DistanceTo(to.PointAt(t)) : double.PositiveInfinity;
        }
        private static bool DirectedBound(Curve from, Curve to, double tolerance)
        {
            var todo = new Stack<Span>();
            todo.Push(new Span { A = from.Domain.T0, B = from.Domain.T1, Start = Distance(from, to, from.Domain.T0), End = Distance(from, to, from.Domain.T1) });
            int work = 0;
            while (todo.Count > 0)
            {
                if (++work > 200000) return false;
                var span = todo.Pop();
                if (span.Start > tolerance || span.End > tolerance) return false;
                double length = from.GetLength(new Interval(span.A, span.B));
                if (!RhinoMath.IsValidDouble(length)) return false;
                // Distance to any fixed target point is 1-Lipschitz along
                // arc length; endpoints certify the entire intervening span.
                if ((span.Start + span.End + length) / 2 <= tolerance) continue;
                double middle = span.A + (span.B - span.A) / 2;
                if (middle <= span.A || middle >= span.B) return false;
                double distance = Distance(from, to, middle);
                todo.Push(new Span { A = middle, B = span.B, Start = distance, End = span.End });
                todo.Push(new Span { A = span.A, B = middle, Start = span.Start, End = distance });
            }
            return true;
        }

        private static void Append(Curve curve, List<Curve> output, double tolerance, double exact, double minimum, int depth, bool fit = true)
        {
            if (depth > 12 || output.Count > 20000) throw new InvalidDataException("线弧转换段数超限。");
            var pc = curve as PolyCurve;
            if (pc != null)
            {
                var parts = pc.DuplicateSegments();
                try { foreach (var part in parts) Append(part, output, tolerance, exact, minimum, depth + 1, fit); }
                finally { foreach (var part in parts) part.Dispose(); }
                return;
            }
            // Preserve native arcs exactly; reconstructing a short arc through
            // three points amplifies roundoff in its circle center and radius.
            if (curve is ArcCurve) { output.Add(curve.DuplicateCurve()); return; }
            Polyline polyline;
            if (curve.TryGetPolyline(out polyline))
            {
                for (int i = 1; i < polyline.Count; i++)
                    output.Add(new LineCurve(XY(polyline[i - 1]), XY(polyline[i])));
                return;
            }
            Circle circle; Arc arc;
            if (curve.TryGetCircle(out circle, exact))
            {
                output.Add(new ArcCurve(new Circle(new Plane(XY(circle.Center), Vector3d.ZAxis), circle.Radius)));
                return;
            }
            if (curve.TryGetArc(out arc, exact))
            {
                output.Add(new ArcCurve(arc));
                return;
            }
            // G1-smooth NURBS may contain exact lines and circular arcs.
            // Split at G2 changes before fitting, preserving existing fillet radii.
            var cuts = new List<double> { curve.Domain.T0 }; double last = curve.Domain.T0, next;
            while (curve.GetNextDiscontinuity(Continuity.G2_continuous, last, curve.Domain.T1, out next))
            {
                if (next <= last || next >= curve.Domain.T1) break;
                cuts.Add(next); last = next;
                if (cuts.Count > 20000) throw new InvalidDataException("曲率分段超限。");
            }
            if (cuts.Count > 1)
            {
                cuts.Add(curve.Domain.T1);
                var rebuilt = new List<Curve>(); double run = double.NaN;
                try
                {
                    for (int i = 1; i < cuts.Count; i++) using (var part = curve.Trim(cuts[i - 1], cuts[i]))
                    {
                        if (part == null) throw new InvalidDataException("无法拆分曲率段。");
                        var analytic = new List<Curve>();
                        try
                        {
                            if (AppendAnalytic(part, analytic, exact, minimum, depth + 1))
                            {
                                if (!double.IsNaN(run)) using (var span = curve.Trim(run, cuts[i - 1]))
                                    Fit(span, rebuilt, tolerance, exact, minimum);
                                run = double.NaN; rebuilt.AddRange(analytic); analytic.Clear();
                            }
                            else
                            {
                                if (!fit) throw new InvalidDataException("不是可证明相同的解析线弧。");
                                if (double.IsNaN(run)) run = cuts[i - 1];
                            }
                        }
                        finally { foreach (var piece in analytic) piece.Dispose(); }
                    }
                    if (!double.IsNaN(run)) using (var span = curve.Trim(run, curve.Domain.T1))
                        Fit(span, rebuilt, tolerance, exact, minimum);
                    output.AddRange(rebuilt);
                }
                catch { foreach (var piece in rebuilt) piece.Dispose(); throw; }
                return;
            }
            if (!fit) throw new InvalidDataException("不是可证明相同的解析线弧。");
            Fit(curve, output, tolerance, exact, minimum);
        }

        private static void Fit(Curve curve, List<Curve> output, double tolerance, double exact, double minimum)
        {
            Arc arc;
            if (curve == null) throw new InvalidDataException("无法读取待拟合曲线段。");
            using (var fitted = curve.ToArcsAndLines(tolerance / 4, 1e-3, minimum, 0))
            {
                if (fitted == null) throw new InvalidDataException("样条无法在指定公差内转换为线弧。");
                fitted.RemoveShortSegments(minimum);
                // ToArcsAndLines is called once per nonanalytic component.
                using (var simple = fitted.Simplify(CurveSimplifyOptions.All, tolerance / 4, 1e-6))
                {
                    var pieces = (simple ?? fitted).DuplicateSegments();
                    try
                    {
                    foreach (var part in pieces)
                    {
                        if (part.IsLinear(exact)) output.Add(new LineCurve(XY(part.PointAtStart), XY(part.PointAtEnd)));
                        else if (part.TryGetArc(out arc, exact))
                            output.Add(part is ArcCurve ? part.DuplicateCurve() : new ArcCurve(arc));
                        else throw new InvalidDataException("线弧转换仍含样条，拒绝写入。");
                    }
                    }
                    finally { foreach (var part in pieces) part.Dispose(); }
                }
            }
        }

        internal static bool Duplicate(Curve a, Curve b, double exact)
        {
            if (a is LineCurve && b is LineCurve)
                return (a.PointAtStart.DistanceTo(b.PointAtStart) <= exact && a.PointAtEnd.DistanceTo(b.PointAtEnd) <= exact) ||
                    (a.PointAtStart.DistanceTo(b.PointAtEnd) <= exact && a.PointAtEnd.DistanceTo(b.PointAtStart) <= exact);
            var aa = a as ArcCurve; var bb = b as ArcCurve;
            if (aa == null || bb == null || aa.Arc.Center.DistanceTo(bb.Arc.Center) > exact || Math.Abs(aa.Radius - bb.Radius) > exact) return false;
            if (a.IsClosed && b.IsClosed) return true;
            return Math.Abs(a.GetLength() - b.GetLength()) <= exact &&
                a.PointAtNormalizedLength(.5).DistanceTo(b.PointAtNormalizedLength(.5)) <= exact &&
                ((a.PointAtStart.DistanceTo(b.PointAtStart) <= exact && a.PointAtEnd.DistanceTo(b.PointAtEnd) <= exact) ||
                (a.PointAtStart.DistanceTo(b.PointAtEnd) <= exact && a.PointAtEnd.DistanceTo(b.PointAtStart) <= exact));
        }
    }
}
