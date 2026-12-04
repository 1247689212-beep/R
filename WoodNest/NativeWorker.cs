using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Rhino.Runtime.InProcess;

namespace WoodNest
{
    // Only detached files and numeric arrays cross the process boundary.
    internal static class NativeWorker
    {
        private static readonly Slot UnrollSlot = new Slot("unroll");
        private static readonly Slot NestSlot = new Slot("nest");

        internal static T Run<T>(string mode, Action<string> write, Func<string, T> read, int milliseconds,
            CancellationToken token)
        {
            var slot = mode == "unroll" ? UnrollSlot : NestSlot;
            lock (slot)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    slot.Start(token);
                    string name = Guid.NewGuid().ToString("N");
                    string stem = Path.Combine(slot.Directory, name);
                    try
                    {
                        write(stem + ".in");
                        token.ThrowIfCancellationRequested();
                        slot.Process.StandardInput.WriteLine(name);
                        slot.Process.StandardInput.Flush();
                        slot.Wait(stem + ".done", milliseconds, token);
                        token.ThrowIfCancellationRequested();
                        if (File.Exists(stem + ".error"))
                            throw new InvalidOperationException(File.ReadAllText(stem + ".error"));
                        return read(stem + ".out");
                    }
                    finally
                    {
                        foreach (string suffix in new[] { ".in", ".done", ".out", ".error" })
                            DeleteFile(stem + suffix);
                    }
                }
                catch (TimeoutException)
                {
                    slot.Stop();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    slot.Stop();
                    throw;
                }
                catch
                {
                    if (slot.Process == null || slot.Process.HasExited) slot.Stop();
                    throw;
                }
            }
        }

        internal static void StopAll()
        {
            lock (UnrollSlot) { UnrollSlot.Stop(); UnrollSlot.InitializationError = null; }
            lock (NestSlot) { NestSlot.Stop(); NestSlot.InitializationError = null; }
        }

        private static void DeleteFile(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private sealed class Slot
        {
            internal Process Process;
            internal string Directory;
            internal string InitializationError;
            private readonly string mode;

            internal Slot(string mode) { this.mode = mode; }

            internal void Start(CancellationToken token)
            {
                if (Process != null && !Process.HasExited) return;
                if (InitializationError != null) throw new InvalidOperationException(InitializationError);
                Stop();
                string dir = Path.GetDirectoryName(typeof(NativeWorker).Assembly.Location);
                string exe = Path.Combine(dir, "WoodNest.Worker.exe");
                if (!File.Exists(exe)) throw new FileNotFoundException("缺少 WoodNest.Worker.exe，请完整解压插件包。", exe);
                Directory = Path.Combine(Path.GetTempPath(), "WoodNest-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(Directory);
                string rhino = Path.GetDirectoryName(typeof(RhinoApp).Assembly.Location);
                var start = new ProcessStartInfo(exe, mode + " \"" + Directory + "\" \"" + rhino + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true
                };
                try
                {
                    Process = System.Diagnostics.Process.Start(start);
                    if (Process == null) throw new InvalidOperationException("无法启动几何计算进程。");
                    Wait(Path.Combine(Directory, "ready"), 15000, token);
                }
                catch (Exception error)
                {
                    if (!(error is OperationCanceledException)) InitializationError = error.Message;
                    Stop();
                    throw;
                }
            }

            internal void Wait(string path, int milliseconds, CancellationToken token)
            {
                var clock = Stopwatch.StartNew();
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (File.Exists(path)) return;
                    if (Process.HasExited) throw new InvalidOperationException("独立计算进程异常退出，本次结果已丢弃。");
                    if (clock.ElapsedMilliseconds >= milliseconds)
                        throw new TimeoutException(milliseconds == 15000 ? "独立计算进程初始化超时。" :
                            mode == "unroll" ? "单件展开超过 2 秒，已跳过。" :
                            milliseconds == 2000 ? "本次 OpenNest 搜索超过 2 秒。" : "本次 OpenNest 搜索用完剩余时间预算。");
                    if (mode == "unroll") RhinoApp.Wait();
                    Thread.Sleep(10);
                }
            }

            internal void Stop()
            {
                if (Process != null)
                {
                    try
                    {
                        if (!Process.HasExited) Process.Kill();
                        Process.WaitForExit(350);
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    finally { Process.Dispose(); Process = null; }
                }
                if (Directory == null) return;
                try
                {
                    foreach (string file in System.IO.Directory.GetFiles(Directory)) DeleteFile(file);
                    System.IO.Directory.Delete(Directory);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally { Directory = null; }
            }
        }

        internal static void SaveUnroll(string path, Brep skin, IEnumerable<Curve> following, double tolerance)
        {
            using (var file = new File3dm())
            {
                file.Settings.ModelAbsoluteTolerance = tolerance;
                file.Objects.AddBrep(skin);
                foreach (var curve in following) file.Objects.AddCurve(curve);
                if (!file.Write(path, 7)) throw new InvalidOperationException("无法保存独立展开所需的几何快照。");
            }
        }

        internal static UnrollOutput LoadUnroll(string path)
        {
            var result = new UnrollOutput();
            try
            {
                using (var file = File3dm.Read(path))
                {
                    if (file == null) throw new InvalidOperationException("展开计算没有返回有效文件。");
                    foreach (var obj in file.Objects)
                    {
                        var brep = obj.Geometry as Brep;
                        var curve = obj.Geometry as Curve;
                        if (brep != null) result.Faces.Add(brep.DuplicateBrep());
                        int index;
                        if (curve != null && int.TryParse(obj.Attributes.GetUserString("WoodNest.Following"), out index))
                            result.Marks.Add(Tuple.Create(index, curve.DuplicateCurve()));
                    }
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        internal sealed class UnrollOutput : IDisposable
        {
            internal readonly List<Brep> Faces = new List<Brep>();
            internal readonly List<Tuple<int, Curve>> Marks = new List<Tuple<int, Curve>>();

            public void Dispose()
            {
                foreach (Brep face in Faces) face.Dispose();
                foreach (var item in Marks) item.Item2.Dispose();
            }
        }

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SetDllDirectory(string path);

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 3 || (args[0] != "unroll" && args[0] != "nest")) return 2;
            string rhino = args[2];
            SetErrorMode(3);
            SetDllDirectory(rhino);
            Environment.SetEnvironmentVariable("PATH", rhino + ";" + Environment.GetEnvironmentVariable("PATH"));
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                string path = Path.Combine(rhino, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            };
            try
            {
                if (args[0] == "unroll") RunUnroller(args[1]);
                else Listen(args[1], Nesting.ProcessWorkerRequest);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        private static void Listen(string directory, Action<string, string> compute)
        {
            File.WriteAllText(Path.Combine(directory, "ready"), "");
            string name;
            while ((name = Console.ReadLine()) != null)
            {
                Guid id;
                if (!Guid.TryParseExact(name, "N", out id)) return;
                string stem = Path.Combine(directory, name);
                try { compute(stem + ".in", stem + ".out"); }
                catch (Exception error) { File.WriteAllText(stem + ".error", error.Message); }
                File.WriteAllText(stem + ".done", "");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunUnroller(string directory)
        {
            using (var core = new RhinoCore(new[] { "/NOSPLASH", "/NOTEMPLATE", "/NOTOOLBAR" }, WindowStyle.NoWindow))
                Listen(directory, Unroll);
        }

        private static void Unroll(string input, string output)
        {
            using (var file = File3dm.Read(input))
            {
                if (file == null) throw new InvalidOperationException("无法读取几何快照。");
                double tol = file.Settings.ModelAbsoluteTolerance;
                Brep skin = null;
                var following = new List<Curve>();
                foreach (var obj in file.Objects)
                {
                    var face = obj.Geometry as Brep;
                    var curve = obj.Geometry as Curve;
                    if (face != null && skin == null && MachiningCurves.IsGeometrySafe(face, tol, true)) skin = face;
                    else if (curve != null && MachiningCurves.IsGeometrySafe(curve, tol)) following.Add(curve);
                    else throw new InvalidOperationException("展开几何校验失败。");
                }
                if (skin == null) throw new InvalidOperationException("展开快照缺少基准面。");
                var unroller = new Unroller(skin) { AbsoluteTolerance = tol, RelativeTolerance = .0001, ExplodeOutput = false };
                using ((object)unroller as IDisposable)
                {
                    foreach (var curve in following) unroller.AddFollowingGeometry(curve);
                    Curve[] curves;
                    Point3d[] points;
                    TextDot[] dots;
                    var faces = unroller.PerformUnroll(out curves, out points, out dots);
                    try
                    {
                        using (var result = new File3dm())
                        using (var attributes = new ObjectAttributes())
                        {
                            if (faces != null) foreach (var face in faces) result.Objects.AddBrep(face);
                            if (curves != null) foreach (var curve in curves)
                            {
                                attributes.SetUserString("WoodNest.Following", unroller.FollowingGeometryIndex(curve).ToString());
                                result.Objects.AddCurve(curve, attributes);
                            }
                            if (!result.Write(output, 7)) throw new InvalidOperationException("无法写入展开结果。");
                        }
                    }
                    finally
                    {
                        if (faces != null) foreach (var face in faces) face.Dispose();
                        if (curves != null) foreach (var curve in curves) curve.Dispose();
                        if (dots != null) foreach (var dot in dots) dot.Dispose();
                    }
                }
            }
        }
    }
}
