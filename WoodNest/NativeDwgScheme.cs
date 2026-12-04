using System;
using System.IO;
using Rhino;
using Rhino.Geometry;

namespace WoodNest
{
    internal static class NativeDwgScheme
    {
        internal static void Apply(RhinoDoc doc)
        {
            // Headless geometry tests have no application export preferences.
            if (doc.IsHeadless) return;
            var view = doc.Views.ActiveView;
            if (view != null)
            {
                var plane = view.ActiveViewport.ConstructionPlane();
                if (plane.Origin.DistanceTo(Point3d.Origin) > 1e-9 || plane.XAxis * Vector3d.XAxis < 1 - 1e-12 || plane.YAxis * Vector3d.YAxis < 1 - 1e-12)
                    throw new InvalidOperationException("原生二维导出需要世界XY工作平面；请先恢复World Top工作平面。");
            }
            string path = Path.Combine(Path.GetTempPath(), "WoodNestNative-" + Guid.NewGuid().ToString("N") + ".ini");
            try
            {
                using (var preset = typeof(NativeDwgScheme).Assembly.GetManifestResourceStream("WoodNest.Laser2004.ini"))
                {
                    if (preset == null) throw new InvalidDataException("缺少原生DWG2004预设，未修改刀线。");
                    // Native export must project top-face engraving too, while
                    // keeping its original Z in the Rhino model.
                    using (var reader = new StreamReader(preset))
                        File.WriteAllText(path, reader.ReadToEnd().Replace("Flatten=0", "Flatten=1"));
                }
                if (!RhinoApp.RunScript("_-AcadSchemes _Import \"" + path + "\" _Enter _Enter", false))
                    throw new InvalidOperationException("无法设置原生DWG2004方案，未修改刀线。");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }
    }
}
