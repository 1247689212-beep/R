using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodNest
{
    internal sealed class Placement
    {
        internal Part Part;
        internal int Sheet;
        internal Transform Transform;
        internal BoundingBox Bounds;
    }

    internal sealed class Layout
    {
        internal double Width, Height, Gap;
        internal double? Margin;
        internal Placement[] Placed;
        internal Part[] Unplaced;
        internal bool Interrupted;
        internal long SearchMilliseconds, NativeMilliseconds, VerificationMilliseconds;
        internal int Sheets { get { return Placed.Length == 0 ? 0 : Placed.Max(p => p.Sheet) + 1; } }

        internal Placement[] OnSheet(int number)
        {
            return Placed.Where(p => p.Sheet == number).ToArray();
        }
    }

    internal static class Nesting
    {
        internal const double Left = 6, Bottom = 6;
        private static readonly object Gate = new object();
        private const string Library = "WoodNest.OpenNest.dll";
        private static IntPtr module;

        private sealed class SearchBudget
        {
            private readonly Stopwatch clock = Stopwatch.StartNew();
            internal readonly CancellationToken Cancellation;
            private readonly double seconds;
            internal long NativeMilliseconds, VerificationMilliseconds;
            internal bool AttemptTimedOut;

            internal SearchBudget(double seconds, CancellationToken cancellation)
            {
                this.seconds = seconds;
                Cancellation = cancellation;
            }

            internal double Remaining { get { return seconds - clock.Elapsed.TotalSeconds; } }
            internal bool Stopped { get { return Cancellation.IsCancellationRequested || Remaining <= .02; } }

            internal bool Enter()
            {
                while (!Stopped)
                    if (Monitor.TryEnter(Gate, 25)) return true;
                return false;
            }

            internal Layout Complete(Layout layout)
            {
                if (Stopped) layout = Interrupted(layout);
                layout.SearchMilliseconds = clock.ElapsedMilliseconds;
                layout.NativeMilliseconds = NativeMilliseconds;
                layout.VerificationMilliseconds = VerificationMilliseconds;
                double width = layout.Width - 2 * Left + Part.Tolerance;
                double height = layout.Height - 2 * Bottom + Part.Tolerance;
                foreach (var part in layout.Unplaced)
                {
                    if (part.SearchIssue != null) continue;
                    var size = part.Box.Diagonal;
                    if (width > 0 && height > 0 && (part.Area > width * height ||
                        Math.Max(size.X, size.Y) > Math.Sqrt(width * width + height * height)))
                        part.SearchIssue = "尺寸超限，扣除边距后，零件面积或跨度超过板材可用范围。";
                    else if (Cancellation.IsCancellationRequested)
                        part.SearchIssue = "搜索已停止，该件尚未排入。";
                    else
                        part.SearchIssue = part.LastSearchFailure ?? (Stopped ? "本轮排样搜索达到时间预算。" : "本轮未找到符合板边和间距的摆放。");
                }
                return layout;
            }
        }

        // ABI from OpenNest v2.96.0.0, src/opennest_cpp/src/capi/nfp_nest_capi.h.
        [StructLayout(LayoutKind.Sequential)]
        private struct Parameters
        {
            internal int PlacementType, Rotations, MutationRate, PopulationSize, Seed;
            internal double CurveTolerance, ClipperScale, Spacing, SheetSpacing, RotationLimit;
            internal int UseHoles, ExploreConcave, ClipByHull, ClipByRects, Simplify, Mode, Generations, NumSeeds, UseParallel;
            internal double TimeBudgetSecs;
            internal int MaxSheets, EdgeSamples, CompactionPasses, TryAllRotations, ExactNfp, StagnationGens, ExactVoids;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SolveNative(
            int partCount, int[] vertices, double[] xy, int[] quantities, int[] rotations,
            int[] holeCounts, int[] holeVertices, double[] holes,
            int sheetCount, int[] sheetVertices, double[] sheetXY, int[] sheetHoleCounts,
            int[] sheetHoleVertices, double[] sheetHoles, ref Parameters parameters,
            [Out] double[] tx, [Out] double[] ty, [Out] double[] angles,
            [Out] int[] sheetIds, [Out] int[] partIds, out int usedSheets, out double fitness);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PackNative(int partCount, int[] vertices, double[] xy, int[] quantities,
            int columns, double gapX, double gapY, double maxWidth,
            [Out] double[] tx, [Out] double[] ty, [Out] double[] angles, [Out] int[] sheetIds);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr library, string name);

        internal static Layout Solve(Part[] parts, double width, double height, double gap, Layout previous, bool optimize)
        {
            return SolveBounded(parts, width, height, gap, previous, optimize, CancellationToken.None);
        }

        internal static Layout SolveStock(Part[] parts, double width, double height, double gap, double margin,
            Layout previous, bool optimize, CancellationToken token)
        {
            if (Math.Min(width, height) <= 2 * margin) throw new InvalidOperationException("板边留量超过可用板宽或板高。");
            if (previous != null && (previous.Width != width || previous.Height != height || previous.Gap != gap || previous.Margin != margin))
                previous = null;
            double x = margin - Left, y = margin - Bottom;
            double usableWidth = width - 2 * x, usableHeight = height - 2 * y;
            var merged = new List<Placement>();
            var unplaced = new List<Part>();
            bool interrupted = false;
            long search = 0, native = 0, verification = 0;
            int sheet = 0;
            foreach (var group in parts.GroupBy(part => part.Stock).OrderBy(g => g.Key))
            {
                Layout seed = null;
                if (previous != null)
                {
                    var prior = previous.Placed.Where(p => p.Part.Stock == group.Key).ToArray();
                    int first = prior.Length == 0 ? 0 : prior.Min(p => p.Sheet);
                    seed = new Layout { Width = usableWidth, Height = usableHeight, Gap = gap,
                        Placed = prior.Select(p => Shift(p, -first, -x, -y)).ToArray(),
                        Unplaced = previous.Unplaced.Where(p => p.Stock == group.Key).ToArray() };
                }
                var layout = SolveBounded(group.ToArray(), usableWidth, usableHeight, gap, seed, optimize, token);
                merged.AddRange(layout.Placed.Select(p => Shift(p, sheet, x, y)));
                unplaced.AddRange(layout.Unplaced);
                sheet += layout.Sheets;
                interrupted |= layout.Interrupted;
                search += layout.SearchMilliseconds;
                native += layout.NativeMilliseconds;
                verification += layout.VerificationMilliseconds;
            }
            return new Layout { Width = width, Height = height, Gap = gap, Margin = margin, Placed = merged.ToArray(),
                Unplaced = unplaced.ToArray(), Interrupted = interrupted, SearchMilliseconds = search,
                NativeMilliseconds = native, VerificationMilliseconds = verification };
        }

        private static Placement Shift(Placement placement, int sheet, double x, double y)
        {
            var move = Transform.Translation(x, y, 0);
            var box = placement.Bounds;
            box.Transform(move);
            return new Placement { Part = placement.Part, Sheet = placement.Sheet + sheet,
                Transform = move * placement.Transform, Bounds = box };
        }

        internal static Layout SolveBounded(Part[] parts, double width, double height, double gap, Layout previous,
            bool optimize, CancellationToken cancellation)
        {
            if (previous != null && (previous.Width != width || previous.Height != height || previous.Gap != gap))
                previous = null;
            var budget = new SearchBudget(optimize ? 20 : 10, cancellation);
            if (!budget.Enter()) return budget.Complete(previous ?? Empty(parts, width, height, gap));
            try
            {
                ResetIssues(parts);
                if (budget.Stopped) return budget.Complete(previous ?? Empty(parts, width, height, gap));
                if (parts.Length == 0) return previous ?? Empty(parts, width, height, gap);
                // The native GA re-sorts by actual envelope area after Clipper2 offsets.
                var ordered = parts.OrderByDescending(part => part.Area).ToArray();
                var best = previous;
                int[] passes = optimize ? new[] { 4, 8 } : new[] { 4 };
                foreach (int rotations in passes)
                {
                    if (budget.Stopped || (budget.Remaining < 4 && (best == null || best.Unplaced.Length > 0))) break;
                    var candidate = Run(ordered, width, height, gap, rotations, 0, budget);
                    if (candidate == null && !budget.AttemptTimedOut && budget.Remaining >= 4)
                        candidate = Run(ordered, width, height, gap, rotations, Part.Chord, budget);
                    if (Better(candidate, best, compact: true)) best = candidate;
                    if (budget.AttemptTimedOut && (best == null || best.Unplaced.Length > 0)) break;
                }
                bool recover = best == null || optimize || ordered.Length >= 24 ||
                    (ordered.Length > 1 && best.Placed.Length == 0);
                best = best ?? Empty(parts, width, height, gap);
                if (recover && !budget.Stopped && best.Unplaced.Length > 0)
                    best = PackRemaining(best, gap, optimize ? 8 : 4, budget,
                        budget.AttemptTimedOut ? Math.Max(1, ordered.Length / 2) : 24);
                return budget.Complete(best);
            }
            finally { Monitor.Exit(Gate); }
        }

        internal static Layout Arrange(Part[] parts, double width, double height, double gap)
        {
            return ArrangeBounded(parts, width, height, gap, CancellationToken.None);
        }

        internal static Layout ArrangeBounded(Part[] parts, double width, double height, double gap,
            CancellationToken cancellation)
        {
            var budget = new SearchBudget(5, cancellation);
            if (!budget.Enter()) return budget.Complete(Empty(parts, width, height, gap));
            try
            {
                ResetIssues(parts);
                if (budget.Stopped) return budget.Complete(Empty(parts, width, height, gap));
                if (parts.Length == 0) return Empty(parts, width, height, gap);
                var ordered = parts.GroupBy(p => p.Type)
                    .OrderByDescending(g => Math.Max(g.First().Box.Diagonal.X, g.First().Box.Diagonal.Y))
                    .SelectMany(g => g).ToArray();
                var row = ArrangeGroups(ordered, width, height, gap, budget);
                if (row != null) return budget.Complete(row);
                var upright = Run(ordered, width, height, gap, 1, 0, budget, true);
                if (upright != null && upright.Unplaced.Length == 0 && upright.Sheets == 1)
                    return budget.Complete(upright);
                var flexible = Run(ordered, width, height, gap, 4, 0, budget, true);
                var best = Better(flexible, upright) ? flexible : upright ?? Empty(parts, width, height, gap);
                if (!budget.Stopped && best.Unplaced.Length > 0)
                    best = PackRemaining(best, gap, 4, budget, arrange: true);
                return budget.Complete(best);
            }
            finally { Monitor.Exit(Gate); }
        }

        private static Layout Empty(Part[] parts, double width, double height, double gap)
        {
            return new Layout { Width = width, Height = height, Gap = gap, Placed = new Placement[0], Unplaced = parts };
        }

        private static void ResetIssues(Part[] parts)
        {
            foreach (Part part in parts) part.SearchIssue = part.LastSearchFailure = null;
        }

        private static Layout Interrupted(Layout layout)
        {
            return new Layout { Width = layout.Width, Height = layout.Height, Gap = layout.Gap, Placed = layout.Placed,
                Unplaced = layout.Unplaced, Interrupted = true };
        }

        private static Layout ArrangeGroups(Part[] parts, double width, double height, double gap, SearchBudget budget)
        {
            var groups = new List<Placement[]>();
            var sizes = new List<Vector3d>();
            foreach (var group in parts.GroupBy(part => part.Type))
            {
                if (budget.Stopped) return null;
                var members = group.ToArray();
                var boxes = new BoundingBox[members.Length];
                var axes = new Transform[members.Length];
                for (int i = 0; i < members.Length; i++) axes[i] = Orient(members[i], width, height, true, out boxes[i]);
                var spans = boxes.Select(box => box.Diagonal).ToArray();
                int columns = spans.All(span => Math.Max(span.X, span.Y) <= 40) ?
                    (int)Math.Ceiling(Math.Sqrt(members.Length / 2.0)) : members.Length;
                double[] x, y;
                if (!PackGrid(spans, columns, gap, 0, budget, out x, out y)) return null;
                sizes.Add(new Vector3d(spans.Select((span, i) => span.X + x[i]).Max(),
                    spans.Select((span, i) => span.Y + y[i]).Max(), 0));
                groups.Add(members.Select((part, i) => new Placement { Part = part,
                    Transform = Transform.Translation(x[i], y[i], 0) * axes[i] }).ToArray());
            }
            double[] gx, gy;
            if (budget.Stopped) return null;
            if (!PackGrid(sizes, 0, gap, width - 2 * Left, budget, out gx, out gy)) return null;
            var placed = groups.SelectMany((group, i) =>
            {
                var move = Transform.Translation(gx[i] + Left, gy[i] + Bottom, 0);
                foreach (var part in group) part.Transform = move * part.Transform;
                return group;
            }).ToArray();
            var result = new Layout { Width = width, Height = height, Gap = gap, Placed = placed, Unplaced = new Part[0] };
            return VerifyCandidate(result, gap, budget);
        }

        private static bool PackGrid(IList<Vector3d> sizes, int columns, double gap, double maxWidth, SearchBudget budget,
            out double[] x, out double[] y)
        {
            int count = sizes.Count;
            x = y = null;
            if (budget.Stopped || count == 0 || sizes.Any(size => !size.IsValid || size.X <= 0 || size.Y <= 0)) return false;
            try
            {
                var result = WorkerCall(budget, writer =>
                {
                    writer.Write(true);
                    writer.Write(count);
                    writer.Write(columns);
                    writer.Write(gap);
                    writer.Write(maxWidth);
                    Write(writer, sizes.SelectMany(size => Rectangle(size.X, size.Y)).ToArray());
                });
                x = result.X;
                y = result.Y;
                return result.Placed == count && x.Length == count && y.Length == count &&
                    !x.Concat(y).Any(value => !Rhino.RhinoMath.IsValidDouble(value));
            }
            catch (TimeoutException) { return false; }
            catch (OperationCanceledException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        private sealed class NativeReply
        {
            internal int Placed;
            internal double[] X, Y, Angles;
            internal int[] Sheets, Ids;
        }

        private static NativeReply WorkerCall(SearchBudget budget, Action<BinaryWriter> write)
        {
            int milliseconds = Math.Max(1, Math.Min(2000, (int)(budget.Remaining * 1000)));
            var clock = Stopwatch.StartNew();
            try
            {
                return NativeWorker.Run("nest", path =>
                {
                    using (var writer = new BinaryWriter(File.Create(path))) write(writer);
                }, path =>
                {
                    using (var reader = new BinaryReader(File.OpenRead(path)))
                        return new NativeReply { Placed = reader.ReadInt32(), X = ReadDoubles(reader), Y = ReadDoubles(reader),
                            Angles = ReadDoubles(reader), Sheets = ReadIntegers(reader), Ids = ReadIntegers(reader) };
                }, milliseconds, budget.Cancellation);
            }
            finally { budget.NativeMilliseconds += clock.ElapsedMilliseconds; }
        }

        internal static void ProcessWorkerRequest(string input, string output)
        {
            using (var reader = new BinaryReader(File.OpenRead(input)))
            {
                bool grid = reader.ReadBoolean();
                int count = reader.ReadInt32();
                if (count <= 0 || count > 50000) throw new InvalidOperationException("排样零件数量无效。");
                var x = new double[count];
                var y = new double[count];
                var angles = new double[count];
                var sheets = new int[count];
                var ids = new int[count];
                var solve = Native();
                int placed;
                if (grid)
                {
                    var address = GetProcAddress(module, "nfp_pack");
                    if (address == IntPtr.Zero) throw new InvalidOperationException("排样引擎缺少网格入口。");
                    var pack = (PackNative)Marshal.GetDelegateForFunctionPointer(address, typeof(PackNative));
                    int columns = reader.ReadInt32();
                    double gap = reader.ReadDouble(), maxWidth = reader.ReadDouble();
                    placed = pack(count, Enumerable.Repeat(4, count).ToArray(), ReadDoubles(reader), null,
                        columns, gap, gap, maxWidth, x, y, angles, sheets);
                }
                else
                {
                    Parameters settings = ReadParameters(reader);
                    var vertices = ReadIntegers(reader);
                    var coordinates = ReadDoubles(reader);
                    var quantities = ReadIntegers(reader);
                    var rotations = ReadIntegers(reader);
                    var holes = ReadIntegers(reader);
                    var holeVertices = ReadIntegers(reader);
                    var holeCoordinates = ReadDoubles(reader);
                    var sheetVertices = ReadIntegers(reader);
                    var sheetCoordinates = ReadDoubles(reader);
                    int used;
                    double fitness;
                    placed = solve(vertices.Length, vertices, coordinates, quantities, rotations, holes,
                        holeVertices, holeCoordinates, count, sheetVertices, sheetCoordinates, null, null, null,
                        ref settings, x, y, angles, sheets, ids, out used, out fitness);
                }
                using (var writer = new BinaryWriter(File.Create(output)))
                {
                    writer.Write(placed);
                    Write(writer, x); Write(writer, y); Write(writer, angles);
                    Write(writer, sheets); Write(writer, ids);
                }
            }
        }

        private static void Write(BinaryWriter writer, int[] values)
        {
            writer.Write(values.Length);
            foreach (int value in values) writer.Write(value);
        }

        private static void Write(BinaryWriter writer, double[] values)
        {
            writer.Write(values.Length);
            foreach (double value in values) writer.Write(value);
        }

        private static int ArraySize(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > 5000000) throw new InvalidDataException("排样数据长度无效。");
            return count;
        }

        private static int[] ReadIntegers(BinaryReader reader)
        {
            var values = new int[ArraySize(reader)];
            for (int i = 0; i < values.Length; i++) values[i] = reader.ReadInt32();
            return values;
        }

        private static double[] ReadDoubles(BinaryReader reader)
        {
            var values = new double[ArraySize(reader)];
            for (int i = 0; i < values.Length; i++) values[i] = reader.ReadDouble();
            return values;
        }

        private static void WriteParameters(BinaryWriter writer, Parameters settings)
        {
            var bytes = new byte[Marshal.SizeOf(typeof(Parameters))];
            var buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.StructureToPtr(settings, buffer, false);
                Marshal.Copy(buffer, bytes, 0, bytes.Length);
                writer.Write(bytes);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static Parameters ReadParameters(BinaryReader reader)
        {
            int size = Marshal.SizeOf(typeof(Parameters));
            var bytes = reader.ReadBytes(size);
            if (bytes.Length != size) throw new InvalidDataException("排样参数不完整。");
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(bytes, 0, buffer, size);
                return (Parameters)Marshal.PtrToStructure(buffer, typeof(Parameters));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static SolveNative Native()
        {
            if (module == IntPtr.Zero)
            {
                string path = Path.Combine(Path.GetDirectoryName(typeof(Nesting).Assembly.Location), Library);
                if (!File.Exists(path)) throw new FileNotFoundException("请将套料引擎与 WoodNest.rhp 放在同一目录。", path);
                module = LoadLibraryEx(path, IntPtr.Zero, 0x1100);
                if (module == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载套料引擎。请使用 64 位 Windows Rhino。");
            }
            var address = GetProcAddress(module, "nfp_nest");
            if (address == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            return (SolveNative)Marshal.GetDelegateForFunctionPointer(address, typeof(SolveNative));
        }

        private static bool FitsOrthogonal(Part part, double width, double height)
        {
            var span = part.AxisBox.Diagonal;
            return Fits(span.X, span.Y, width, height) || Fits(span.Y, span.X, width, height);
        }

        private static bool Fits(double x, double y, double width, double height)
        {
            return x <= width - 2 * Left + Part.Tolerance && y <= height - 2 * Bottom + Part.Tolerance;
        }

        private static Transform Orient(Part part, double width, double height, bool upright, out BoundingBox bounds)
        {
            double angle = -part.OrthogonalAxis.GetValueOrDefault();
            bounds = part.AxisBox;
            var size = bounds.Diagonal;
            if (upright && size.X > 1.35 * size.Y && Fits(size.Y, size.X, width, height))
            {
                angle += Math.PI / 2;
                bounds = new BoundingBox(new Point3d(-bounds.Max.Y, bounds.Min.X, 0),
                    new Point3d(-bounds.Min.Y, bounds.Max.X, 0));
            }
            return Transform.Translation(-bounds.Min.X, -bounds.Min.Y, 0) *
                Transform.Rotation(angle, Vector3d.ZAxis, Point3d.Origin);
        }

        private static Layout PackRemaining(Layout best, double gap, int rotations,
            SearchBudget budget, int maxBatchSize = 24, bool arrange = false)
        {
            var remaining = best.Unplaced.OrderByDescending(part => part.Area).ToArray();
            var fallback = arrange ? ShelfFallback(remaining, best.Width, best.Height, gap, rotations, budget) : null;
            if (fallback != null)
            {
                int additional = fallback.Sheets;
                foreach (var item in fallback.Placed) item.Sheet += best.Sheets;
                fallback.Placed = best.Placed.Concat(fallback.Placed).ToArray();
                if (fallback.Unplaced.Length == 0 && additional == 1) return fallback;
            }
            var pending = new Queue<Part[]>(RecoveryBatches(remaining, Math.Min(maxBatchSize, 24)));
            var result = Empty(new Part[0], best.Width, best.Height, gap);
            var placed = new List<Placement>(best.Placed);
            var unplaced = new List<Part>();
            int sheets = best.Sheets;
            while (pending.Count > 0 && !budget.Stopped)
            {
                var next = pending.Dequeue();
                unplaced.AddRange(next.Where(p => p.SearchIssue != null));
                var batch = next.Where(p => p.SearchIssue == null).ToArray();
                if (batch.Length == 0) continue;
                var candidate = arrange && batch.Length == 1 ? PlaceSingle(batch[0], best.Width, best.Height, gap, rotations, budget) :
                    Run(batch, best.Width, best.Height, gap, Math.Min(rotations, 4), 0, budget, arrange);
                var missing = candidate == null ? batch : candidate.Unplaced;
                if (candidate != null)
                {
                    int count = candidate.Sheets;
                    foreach (var item in candidate.Placed) item.Sheet += sheets;
                    placed.AddRange(candidate.Placed);
                    sheets += count;
                }
                if (missing.Length == 0) continue;
                if (batch.Length == 1) unplaced.Add(missing[0]);
                else if (missing.Length == 1) pending.Enqueue(missing);
                else
                {
                    int middle = missing.Length / 2;
                    pending.Enqueue(missing.Take(middle).ToArray());
                    pending.Enqueue(missing.Skip(middle).ToArray());
                }
            }
            result.Placed = placed.ToArray();
            result.Unplaced = unplaced.Concat(pending.SelectMany(batch => batch)).OrderBy(p => p.Number).ToArray();
            return Better(fallback, result) ? fallback : result;
        }

        private static Layout ShelfFallback(Part[] parts, double width, double height, double gap, int rotations, SearchBudget budget)
        {
            var placed = new List<Placement>();
            var unplaced = new List<Part>();
            double spacing = Math.Max(.004, gap);
            double x = Left, y = Bottom, rowHeight = 0;
            int sheet = 0;
            foreach (var part in parts)
            {
                if (budget.Stopped) return null;
                Transform transform;
                Vector3d size;
                if (part.SearchIssue != null || !ShelfOrientation(part, width, height, rotations, out transform, out size))
                {
                    unplaced.Add(part);
                    continue;
                }
                if (x + size.X > width - Left + 1e-8)
                {
                    x = Left;
                    y += rowHeight + spacing;
                    rowHeight = 0;
                }
                if (y + size.Y > height - Bottom + 1e-8)
                {
                    sheet++;
                    x = Left;
                    y = Bottom;
                    rowHeight = 0;
                }
                placed.Add(new Placement { Part = part, Sheet = sheet, Transform = Transform.Translation(x, y, 0) * transform });
                x += size.X + spacing;
                rowHeight = Math.Max(rowHeight, size.Y);
            }
            if (placed.Count == 0) return null;
            var layout = new Layout { Width = width, Height = height, Gap = gap,
                Placed = placed.ToArray(), Unplaced = unplaced.ToArray() };
            return VerifyCandidate(layout, gap, budget);
        }

        private static bool ShelfOrientation(Part part, double width, double height, int rotations, out Transform transform,
            out Vector3d size)
        {
            BoundingBox bounds;
            transform = Orient(part, width, height, false, out bounds);
            size = bounds.Diagonal;
            if (size.X <= width - 2 * Left + 1e-8 && size.Y <= height - 2 * Bottom + 1e-8) return true;
            if (rotations <= 1 || size.Y > width - 2 * Left + 1e-8 || size.X > height - 2 * Bottom + 1e-8) return false;
            transform = Transform.Translation(size.Y, 0, 0) * Transform.Rotation(Math.PI / 2, Vector3d.ZAxis, Point3d.Origin) * transform;
            size = new Vector3d(size.Y, size.X, size.Z);
            return true;
        }

        private static IEnumerable<Part[]> RecoveryBatches(IEnumerable<Part> parts, int partLimit)
        {
            const int vertexLimit = 480;
            var batch = new List<Part>();
            var types = new HashSet<int>();
            int weight = 0;
            foreach (var part in parts)
            {
                int vertices = part.Polygons.Sum(loop => loop.Count);
                int cost = 12 + (types.Contains(part.Type) ? 0 : vertices);
                if (batch.Count > 0 && (batch.Count >= partLimit || weight + cost > vertexLimit))
                {
                    yield return batch.ToArray();
                    batch.Clear();
                    types.Clear();
                    weight = 0;
                }
                weight += 12 + (types.Add(part.Type) ? vertices : 0);
                batch.Add(part);
            }
            if (batch.Count > 0) yield return batch.ToArray();
        }

        private static Layout PlaceSingle(Part part, double width, double height, double gap,
            int rotations, SearchBudget budget)
        {
            Transform transform;
            Vector3d size;
            if (!ShelfOrientation(part, width, height, rotations, out transform, out size))
                return rotations > 1 ? Run(new[] { part }, width, height, gap, rotations, 0, budget) : null;
            var layout = Empty(new Part[0], width, height, gap);
            layout.Placed = new[] { new Placement { Part = part, Transform = Transform.Translation(Left, Bottom, 0) * transform } };
            return VerifyCandidate(layout, gap, budget);
        }

        private static Layout Run(Part[] parts, double width, double height,
            double gap, int rotations, double extraClearance, SearchBudget budget, bool arrange = false)
        {
            budget.AttemptTimedOut = false;
            if (budget.Stopped) return null;
            Part[] skipped = parts.Where(part => part.SearchIssue != null).ToArray();
            parts = parts.Where(part => part.SearchIssue == null).ToArray();
            if (parts.Length == 0) return Empty(skipped, width, height, gap);
            bool optimize = rotations > 1;
            double guard = extraClearance + (!arrange && parts.Any(p => p.Approximate) ? 2 * Part.Chord + .005 : 0);
            double spanX = width - 2 * (Left + guard), spanY = height - 2 * (Bottom + guard);
            if (!(spanX > 0 && spanY > 0)) return null;
            var axes = new Transform[parts.Length];
            var outlines = new double[parts.Length][];
            var holes = new double[parts.Length][][];
            var allowed = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (budget.Stopped) return null;
                Part part = parts[i];
                BoundingBox bounds;
                axes[i] = Orient(part, width, height, arrange, out bounds);
                outlines[i] = arrange ? Rectangle(bounds.Diagonal.X, bounds.Diagonal.Y) :
                    Coordinates(part.Polygons[0], axes[i]);
                holes[i] = new double[0][];
                if (!ValidPolygon(outlines[i]) || holes[i].Any(hole => !ValidPolygon(hole)))
                {
                    part.SearchIssue = "排样代理轮廓退化或坐标无效。";
                    return null;
                }
                if (!arrange && rotations > 4 && part.OrthogonalAxis.HasValue && FitsOrthogonal(part, width, height))
                    allowed[i] = 4;
            }
            var groups = IdenticalProxies(outlines, holes, allowed, budget);
            if (groups == null) return null;
            var representatives = groups.Select(indices => indices[0]).ToArray();
            var instances = groups.SelectMany(indices => indices).ToArray();
            var expected = groups.SelectMany((indices, group) => Enumerable.Repeat(group, indices.Count)).ToArray();
            var allHoles = representatives.SelectMany(i => holes[i]).ToArray();
            var sheet = Rectangle(spanX, spanY);
            int count = parts.Length;
            double spacing = Math.Max(.004, gap + guard * 2);
            var config = new Parameters
            {
                PlacementType = 1, Rotations = rotations, MutationRate = 20,
                PopulationSize = optimize ? 14 : 4, Seed = 93211, CurveTolerance = .001,
                // OpenNest offsets each part by Spacing/2 using Clipper2. Setting
                // SheetSpacing to the same half-gap keeps that envelope inside the sheet.
                ClipperScale = 1e7, Spacing = spacing, SheetSpacing = arrange ? 0 : spacing / 2, RotationLimit = 360,
                Mode = 1, Generations = optimize ? 18 : 1, NumSeeds = 1, TimeBudgetSecs = 1.75,
                EdgeSamples = optimize ? 12 : 0, CompactionPasses = optimize ? 2 : 0,
                TryAllRotations = optimize ? 1 : 0,
                ExactVoids = allHoles.Length > 0 ? 1 : 0,
                UseParallel = count >= 24 ? 1 : 0
            };

            var coordinates = representatives.SelectMany(i => outlines[i]).ToArray();
            var vertexCounts = representatives.Select(i => outlines[i].Length / 2).ToArray();
            var quantities = groups.Select(indices => indices.Count).ToArray();
            var partRotations = representatives.Select(i => allowed[i]).ToArray();
            var holeCounts = representatives.Select(i => holes[i].Length).ToArray();
            var holeVertices = allHoles.Select(h => h.Length / 2).ToArray();
            var holeCoordinates = allHoles.SelectMany(h => h).ToArray();
            var sheetVertices = Enumerable.Repeat(4, count).ToArray();
            var sheetsXY = Enumerable.Range(0, count).SelectMany(i => sheet).ToArray();
            double time = budget.Remaining;
            if (budget.Stopped) return null;
            config.TimeBudgetSecs = Math.Min(config.TimeBudgetSecs, Math.Max(.01, time - .15));
            NativeReply response;
            try
            {
                response = WorkerCall(budget, writer =>
                {
                    writer.Write(false);
                    writer.Write(count);
                    WriteParameters(writer, config);
                    Write(writer, vertexCounts);
                    Write(writer, coordinates);
                    Write(writer, quantities);
                    Write(writer, partRotations);
                    Write(writer, holeCounts);
                    Write(writer, holeVertices);
                    Write(writer, holeCoordinates);
                    Write(writer, sheetVertices);
                    Write(writer, sheetsXY);
                });
            }
            catch (OperationCanceledException) { return null; }
            catch (TimeoutException error)
            {
                budget.AttemptTimedOut = true;
                foreach (var part in parts) part.LastSearchFailure = parts.Length == 1 ? error.Message : "所在批次搜索超时。" + error.Message;
                if (parts.Length == 1) parts[0].SearchIssue = error.Message;
                return null;
            }
            catch (InvalidOperationException error)
            {
                foreach (var part in parts) part.LastSearchFailure = "排样进程或引擎异常。" + error.Message;
                return null;
            }
            int placed = response.Placed;
            var tx = response.X;
            var ty = response.Y;
            var angles = response.Angles;
            var sheets = response.Sheets;
            var ids = response.Ids;
            if (budget.Stopped) return null;
            if (placed < 0 || tx.Length != count || ty.Length != count || angles.Length != count || sheets.Length != count ||
                tx.Concat(ty).Concat(angles).Any(value => !Rhino.RhinoMath.IsValidDouble(value)) ||
                sheets.Count(s => s >= 0) != placed || sheets.Any(s => s >= count) ||
                !ids.SequenceEqual(expected))
            {
                foreach (var part in parts) part.LastSearchFailure = "排样引擎返回的布局无效，已舍弃。";
                return null;
            }

            // The C ABI emits expanded instances in source order. Each keeps its own transform and precision curves.
            var sheetMap = sheets.Where(s => s >= 0).Distinct().OrderBy(s => s)
                .Select((value, index) => new { value, index }).ToDictionary(s => s.value, s => s.index);
            var result = new Layout { Width = width, Height = height, Gap = gap,
                Unplaced = Enumerable.Range(0, count).Where(i => sheets[i] < 0)
                    .Select(i => parts[instances[i]]).Concat(skipped).OrderBy(p => p.Number).ToArray(),
                Placed = Enumerable.Range(0, count).Where(i => sheets[i] >= 0).Select(i => new Placement
                {
                    Part = parts[instances[i]], Sheet = sheetMap[sheets[i]],
                    Transform = Transform.Translation(tx[i] + Left + guard, ty[i] + Bottom + guard, 0) *
                        Transform.Rotation(angles[i] * Math.PI / 180, Vector3d.ZAxis, Point3d.Origin) * axes[instances[i]]
                }).ToArray() };
            return VerifyCandidate(result, gap, budget);
        }

        private static List<List<int>> IdenticalProxies(double[][] outlines, double[][][] holes, int[] rotations,
            SearchBudget budget)
        {
            var groups = new List<List<int>>();
            var buckets = new Dictionary<int, List<List<int>>>();
            for (int i = 0; i < outlines.Length; i++)
            {
                if (budget.Stopped) return null;
                int hash = ProxyHash(rotations[i], outlines[i]);
                foreach (var hole in holes[i]) hash = ProxyHash(hash, hole);
                List<List<int>> bucket;
                if (!buckets.TryGetValue(hash, out bucket)) buckets.Add(hash, bucket = new List<List<int>>());
                var match = bucket.FirstOrDefault(indices =>
                {
                    int first = indices[0];
                    return rotations[i] == rotations[first] && holes[i].Length == holes[first].Length &&
                        outlines[i].SequenceEqual(outlines[first]) &&
                        holes[i].Select((hole, h) => hole.SequenceEqual(holes[first][h])).All(equal => equal);
                });
                if (match == null)
                {
                    match = new List<int>();
                    groups.Add(match);
                    bucket.Add(match);
                }
                match.Add(i);
            }
            return groups;
        }

        private static int ProxyHash(int hash, double[] points)
        {
            unchecked
            {
                hash = hash * 31 + points.Length;
                foreach (double coordinate in points) hash = hash * 31 + coordinate.GetHashCode();
                return hash;
            }
        }

        private static double[] Coordinates(Polyline loop, Transform orientation)
        {
            return loop.Take(loop.Count - 1).SelectMany(p =>
            {
                p.Transform(orientation);
                return new[] { p.X, p.Y };
            }).ToArray();
        }

        private static bool ValidPolygon(double[] points)
        {
            if (points.Length < 6 || points.Any(n => double.IsNaN(n) || double.IsInfinity(n) || Math.Abs(n) > 1e8)) return false;
            double area = 0;
            for (int i = 0; i < points.Length; i += 2)
            {
                int j = (i + 2) % points.Length;
                area += points[i] * points[j + 1] - points[j] * points[i + 1];
            }
            return Math.Abs(area) > Part.Tolerance * Part.Tolerance;
        }

        private static IEnumerable<int> UsableHoles(Part part)
        {
            for (int i = 1; i < part.Loops.Length; i++)
                if (!part.Marks.Any(mark => TouchesHole(mark.Curve, part.Loops[i])))
                    yield return i;
        }

        private static bool TouchesHole(Curve mark, Curve hole)
        {
            if (!BoundingBox.Intersection(mark.GetBoundingBox(true), hole.GetBoundingBox(true)).IsValid)
                return false;
            if (hole.Contains(mark.PointAtStart, Plane.WorldXY, Part.Tolerance) != PointContainment.Outside)
                return true;
            using (var crossings = Intersection.CurveCurve(mark, hole, Part.Tolerance, Part.Tolerance))
                return crossings == null || crossings.Count > 0;
        }

        private static double[] Rectangle(double x, double y)
        {
            return new[] { 0.0, 0, x, 0, x, y, 0, y };
        }

        internal static bool Valid(Layout layout, double gap)
        {
            string reason;
            return Validate(layout, gap, null, out reason);
        }

        private static Layout VerifyCandidate(Layout layout, double gap, SearchBudget budget)
        {
            var clock = Stopwatch.StartNew();
            string reason = null;
            try
            {
                if (MachiningCurves.OnUiThread(() => Validate(layout, gap, budget, out reason))) return layout;
                if (reason != null)
                    foreach (var item in layout.Placed) item.Part.LastSearchFailure = reason;
                return null;
            }
            finally { budget.VerificationMilliseconds += clock.ElapsedMilliseconds; }
        }

        private static bool Validate(Layout layout, double gap, SearchBudget budget, out string reason)
        {
            MachiningCurves.RequireUiThread();
            reason = null;
            const double numeric = .00001;
            double safeSeparation = Math.Max(0, gap - numeric);
            foreach (var sheet in layout.Placed.GroupBy(p => p.Sheet))
            {
                var placements = sheet.ToArray();
                var outlines = new Curve[placements.Length];
                using (var index = new RTree())
                try
                {
                    for (int i = 0; i < placements.Length; i++)
                    {
                        if (budget != null && budget.Stopped) return false;
                        var p = placements[i];
                        var clock = Stopwatch.StartNew();
                        if (!p.Transform.IsValid)
                        {
                            reason = "精确复核失败，候选方案中 " + p.Part.Number + " 号零件的摆放变换无效。";
                            return false;
                        }
                        var b = p.Bounds = p.Part.Loops[0].GetBoundingBox(p.Transform);
                        if (!b.IsValid || b.Min.X < Left - numeric || b.Min.Y < Bottom - numeric ||
                            b.Max.X > layout.Width - Left + numeric || b.Max.Y > layout.Height - Bottom + numeric)
                        {
                            reason = "精确复核失败，候选方案中 " + p.Part.Number + " 号零件越过可用板边或边界无效。";
                            return false;
                        }
                        var query = b;
                        query.Inflate(gap + numeric);
                        bool clear = true;
                        index.Search(query, (sender, hit) =>
                        {
                            int j = hit.Id;
                            var a = placements[j].Bounds;
                            double dx = Math.Max(0, Math.Max(a.Min.X - b.Max.X, b.Min.X - a.Max.X));
                            double dy = Math.Max(0, Math.Max(a.Min.Y - b.Max.Y, b.Min.Y - a.Max.Y));
                            bool separated = safeSeparation == 0 ? dx > 0 || dy > 0 :
                                dx * dx + dy * dy >= safeSeparation * safeSeparation;
                            if (budget != null && (budget.Stopped || clock.ElapsedMilliseconds >= 2000)) clear = false;
                            else if (!separated)
                            {
                                if (outlines[i] == null) outlines[i] = MovedOutline(p);
                                if (outlines[j] == null) outlines[j] = MovedOutline(placements[j]);
                                clear = outlines[i] != null && outlines[j] != null &&
                                    CheckPair(outlines[i], outlines[j], p, placements[j], gap);
                            }
                            if (!clear) hit.Cancel = true;
                        });
                        if (budget != null && clock.ElapsedMilliseconds >= 2000)
                        {
                            p.Part.SearchIssue = "单件排样几何复核超过 2 秒，已跳过。";
                            return false;
                        }
                        if (budget != null && budget.Stopped) return false;
                        if (!clear || !index.Insert(b, i))
                        {
                            reason = "精确复核失败，候选方案中 " + p.Part.Number + " 号零件与邻件的轮廓、间距或孔内位置未通过检查。";
                            return false;
                        }
                    }
                }
                finally { foreach (var outline in outlines) if (outline != null) outline.Dispose(); }
            }
            return true;
        }

        private static Curve MovedOutline(Placement placement)
        {
            var curve = placement.Part.Loops[0].DuplicateCurve();
            if (curve.Transform(placement.Transform)) return curve;
            curve.Dispose();
            return null;
        }

        private static bool CheckPair(Curve a, Curve b, Placement first, Placement second, double gap)
        {
            switch (Inventory.Relationship(a, b))
            {
                case RegionContainment.Disjoint: return Clearance(a, b, gap);
                case RegionContainment.AInsideB: return FitsHole(a, second, gap);
                case RegionContainment.BInsideA: return FitsHole(b, first, gap);
                default: return false;
            }
        }

        private static bool FitsHole(Curve inside, Placement carrier, double gap)
        {
            foreach (int index in UsableHoles(carrier.Part))
                using (var hole = carrier.Part.Loops[index].DuplicateCurve())
                    if (hole.Transform(carrier.Transform) &&
                        Inventory.Relationship(inside, hole) == RegionContainment.AInsideB &&
                        Clearance(inside, hole, gap)) return true;
            return false;
        }

        private static bool Clearance(Curve a, Curve b, double gap)
        {
            Point3d from, to;
            return gap == 0 || (a.ClosestPoints(b, out from, out to) && from.DistanceTo(to) >= gap - .00001);
        }

        private static bool Better(Layout a, Layout b, bool compact = false)
        {
            if (a == null) return false;
            if (b == null) return true;
            if (a.Placed.Length != b.Placed.Length) return a.Placed.Length > b.Placed.Length;
            if (a.Sheets != b.Sheets) return a.Sheets < b.Sheets;
            var aUsed = a.Placed.GroupBy(p => p.Sheet).Sum(s => s.Max(p => p.Bounds.Max.Y));
            var bUsed = b.Placed.GroupBy(p => p.Sheet).Sum(s => s.Max(p => p.Bounds.Max.Y));
            var comparison = Math.Round(aUsed, 2).CompareTo(Math.Round(bUsed, 2));
            if (compact && comparison != 0) return comparison < 0;
            int split = GroupSplits(a).CompareTo(GroupSplits(b));
            if (split != 0) return split < 0;
            var grouped = GroupDistance(a).CompareTo(GroupDistance(b));
            return grouped < 0 || (grouped == 0 && comparison < 0);
        }

        private static int GroupSplits(Layout layout)
        {
            return layout.Placed.GroupBy(p => p.Part.Type).Sum(g => g.Select(p => p.Sheet).Distinct().Count() - 1);
        }

        private static double GroupDistance(Layout layout)
        {
            return layout.Placed.GroupBy(p => new { p.Part.Type, p.Sheet }).Sum(g =>
                g.Sum(p => g.Sum(q => p.Bounds.Center.DistanceTo(q.Bounds.Center))) / g.Count());
        }
    }
}
