using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Xml.Linq;

internal static class CreateToolbar
{
    private const string Bar = "d74c2168-17dd-44d8-af52-4f6e81a3908e";
    private const string GroupItem = "60970540-44a6-4227-91e4-c3e6ccecf099";
    private const string FlatIcon = "bb0018b2-e66c-46f1-81ba-5cdc9e83aae0";
    private const string NestIcon = "2b99b088-00e6-4daa-932a-39fc4b515466";
    private const string FilletIcon = "bea311eb-13fb-4d51-83cb-c465f5b7df23";
    private const string NodeIcon = "1d9f381d-d4a8-47cf-9595-60d20eb568cb";
    private const string FlatMacro = "9ba59102-8e74-4434-9b98-04cec6744a92";
    private const string NestMacro = "6ab5a7d7-2e9a-4948-b862-92c2bebbf86a";
    private const string FilletMacro = "e9e6438c-35cc-45ed-91c3-aba56295a77c";
    private const string ReportMacro = "ea81e6eb-437d-44e1-8344-ecb05cd47b2a";
    private const string NodeMacro = "3bf58c79-d722-405d-8a30-a644a5aea202";
    private static readonly Color Ink = Color.FromArgb(37, 53, 61);
    private static readonly Color Wood = Color.FromArgb(246, 193, 106);
    private static readonly Color Edge = Color.FromArgb(193, 121, 56);
    private static readonly Color Teal = Color.FromArgb(39, 154, 148);

    private static void Main(string[] args)
    {
        string output = args[0], icons = Path.Combine(output, "图标");
        Directory.CreateDirectory(icons);
        var bitmaps = new XElement("bitmaps");
        var scales = new[] { 16, 24, 32 };
        var sizeTags = new[] { "small_bitmap", "normal_bitmap", "large_bitmap" };
        using (var fillet = new Bitmap(args[1]))
        using (var node = new Bitmap(args[2]))
        {
            for (int i = 0; i < scales.Length; i++)
            {
                int size = scales[i];
                using (var atlas = new Bitmap(size * 4, size, PixelFormat.Format32bppArgb))
                using (var canvas = Graphics.FromImage(atlas))
                using (var flat = Draw(size, true))
                using (var nest = Draw(size, false))
                using (var stream = new MemoryStream())
                {
                    canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    canvas.DrawImageUnscaled(flat, 0, 0);
                    canvas.DrawImage(fillet, size + 1, 1, size - 2, size - 2);
                    canvas.DrawImageUnscaled(nest, size * 2, 0);
                    canvas.DrawImage(node, size * 3 + 1, 1, size - 2, size - 2);
                    atlas.Save(stream, ImageFormat.Png);
                    bitmaps.Add(new XElement(sizeTags[i], A("item_width", size), A("item_height", size),
                        new XElement("bitmap_item", A("guid", FlatIcon), A("index", 0)),
                        new XElement("bitmap_item", A("guid", FilletIcon), A("index", 1)),
                        new XElement("bitmap_item", A("guid", NestIcon), A("index", 2)),
                        new XElement("bitmap_item", A("guid", NodeIcon), A("index", 3)),
                        new XElement("bitmap", Convert.ToBase64String(stream.ToArray()))));
                }
            }
            SavePreview(fillet, Path.Combine(icons, "WoodFilletR13.png"));
            SavePreview(node, Path.Combine(icons, "WoodDieNode.png"));
        }
        using (var flat = Draw(96, true)) flat.Save(Path.Combine(icons, "WoodNestFlatten.png"), ImageFormat.Png);
        using (var nest = Draw(96, false)) nest.Save(Path.Combine(icons, "WoodNest.png"), ImageFormat.Png);

        var group = new XElement("tool_bar_group", A("guid", "13450e38-b54b-4bf7-8aae-3afc5bea4d31"),
            A("dock_bar_guid32", Guid.Empty), A("dock_bar_guid64", "c4c25a93-6415-4781-b646-16fb360b0745"),
            A("active_tool_bar_group", GroupItem), A("single_file", "False"), A("hide_single_tab", "True"),
            A("point_floating", "160,160"), Text("text", "木板加工", "WoodNest"),
            new XElement("tool_bar_group_item", A("guid", GroupItem), A("major_version", 2), A("minor_version", 9),
                Text("text", "木板加工", "WoodNest"), new XElement("tool_bar_id", Bar)),
            new XElement("dock_bar_info", A("dpi_scale", 100), A("dock_bar", "False"), A("docking", "True"),
                A("horz", "True"), A("visible", "True"), A("floating", "True"), A("mru_float_style", 8192),
                A("mru_width", 150), A("point_pos", "160,160"), A("float_point", "160,160"), A("float_size", "168,66")));
        var toolbar = new XElement("tool_bar", A("guid", Bar), A("bitmap_id", NestIcon),
            Text("text", "木板加工", "WoodNest"),
            Button("15f6c2bc-5ea4-470a-87e9-32656aa77a9b", FlatMacro, "铺平木板", "Flatten boards"),
            Button("816ede00-99a1-4dbf-ab02-947d598cce43", NestMacro, "木板套料", "Nest parts"),
            Button("c60bc12e-696e-4b59-9bbf-e1f2c70f60ec", FilletMacro, "卡口倒圆", "Round slots", ReportMacro),
            Button("e47e3820-1c5a-4fd2-b919-1193917e9ac2", NodeMacro, "刀模打节点", "Add die nicks"));
        var root = new XElement("RhinoUI", A("major_ver", 3), A("minor_ver", 0),
            A("guid", "062678a8-fce6-491a-844a-525fabefcab5"), A("localize", "True"),
            A("default_language_id", 2052), A("dpi_scale", 100), new XElement("extend_rhino_menus"), new XElement("menus"),
            new XElement("tool_bar_groups", group), new XElement("tool_bars", toolbar),
            new XElement("macros",
                Macro(FlatMacro, FlatIcon, "铺平木板至 Z=0", "Flatten boards to Z=0", "WoodNestFlatten"),
                Macro(FilletMacro, FilletIcon, "卡口倒圆", "Round slots", "WoodFilletR13"),
                Macro(ReportMacro, FilletIcon, "查看卡口加工报告", "Show fillet report", "WoodFilletReport"),
                Macro(NestMacro, NestIcon, "木板套料", "Nest parts on sheets", "WoodNest"),
                Macro(NodeMacro, NodeIcon, "刀模打节点", "Add die nicks", "WoodDieNode")),
            bitmaps, new XElement("scripts"));
        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(Path.Combine(output, "WoodNest.rui"));
    }

    private static void SavePreview(Bitmap source, string path)
    {
        using (var preview = new Bitmap(96, 96, PixelFormat.Format32bppArgb))
        using (var canvas = Graphics.FromImage(preview))
        {
            canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
            canvas.DrawImage(source, 0, 0, 96, 96);
            preview.Save(path, ImageFormat.Png);
        }
    }

    private static XElement Button(string id, string macro, string zh, string en, string right = null)
    {
        return new XElement("tool_bar_item", A("guid", id), Text("text", zh, en), new XElement("left_macro_id", macro),
            right == null ? null : new XElement("right_macro_id", right));
    }

    private static XElement Macro(string id, string icon, string zh, string en, string command)
    {
        return new XElement("macro_item", A("guid", id), A("bitmap_id", icon), Text("text", zh, en),
            Text("tooltip", zh, en), new XElement("script", "! _" + command));
    }

    private static XElement Text(string tag, string zh, string en)
    {
        return new XElement(tag, new XElement("locale_1033", en), new XElement("locale_2052", zh));
    }

    private static XAttribute A(string name, object value) { return new XAttribute(name, value); }

    private static Bitmap Draw(int size, bool flatten)
    {
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(size / 32f, size / 32f);
            if (flatten)
            {
                Polygon(g, Edge, 4, 25, 22, 25, 29, 21, 29, 24, 22, 29, 4, 29);
                Polygon(g, Wood, 4, 25, 12, 21, 29, 21, 22, 25);
                Polygon(g, Edge, 11, 3, 16, 5, 10, 17, 7, 18, 3, 16);
                Polygon(g, Wood, 3, 16, 10, 3, 14, 4, 7, 18);
                Polygon(g, Teal, 22, 4, 26, 4, 26, 12, 30, 12, 24, 18, 18, 12, 22, 12);
            }
            else
            {
                Polygon(g, Teal, 3, 4, 29, 4, 29, 28, 3, 28);
                Polygon(g, Wood, 6.5f, 7.5f, 16, 7.5f, 16, 13, 12, 13, 12, 24.5f, 6.5f, 24.5f);
                Polygon(g, Wood, 19, 7.5f, 25.5f, 7.5f, 25.5f, 17, 19, 17);
                Polygon(g, Wood, 15.5f, 20.5f, 25.5f, 20.5f, 25.5f, 24.5f, 15.5f, 24.5f);
            }
        }
        return image;
    }

    private static void Polygon(Graphics g, Color color, params float[] xy)
    {
        var points = new PointF[xy.Length / 2];
        for (int i = 0; i < points.Length; i++) points[i] = new PointF(xy[2 * i], xy[2 * i + 1]);
        using (var brush = new SolidBrush(color))
        using (var outline = new Pen(Ink, 1.35f) { LineJoin = LineJoin.Round })
        {
            g.FillPolygon(brush, points);
            g.DrawPolygon(outline, points);
        }
    }
}
