using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input.Custom;
using Rhino.UI;

namespace WoodDieNode
{
    internal sealed class UncutHighlight : DisplayConduit, IDisposable
    {
        private static readonly Dictionary<uint, UncutHighlight> Active = new Dictionary<uint, UncutHighlight>();
        private static readonly Dictionary<uint, UncutHighlight> Rejected = new Dictionary<uint, UncutHighlight>();
        private static readonly Color EdgeColor = Color.FromArgb(92, 14, 14);
        private static readonly Color HighlightColor = Color.Red;
        private static readonly DismissClick Click = new DismissClick();
        private readonly uint documentId;
        private readonly List<HighlightedPart> parts;

        private sealed class HighlightedPart : IDisposable
        {
            internal readonly Curve[] Curves;
            internal readonly Curve Blocker;
            internal readonly Point3d BlockedPoint;
            internal readonly BoundingBox Bounds;
            internal readonly string Label;

            internal HighlightedPart(PartReview review, bool rejected)
            {
                Curves = review.Boundaries.Select(curve => curve.DuplicateCurve()).ToArray();
                Blocker = review.Blocker == null ? null : review.Blocker.DuplicateCurve();
                BlockedPoint = review.BlockedPoint;
                BoundingBox bounds = BoundingBox.Empty;
                foreach (Curve curve in Curves) bounds.Union(curve.GetBoundingBox(true));
                Bounds = bounds;
                Label = rejected ? "铺平 / 套料待查" : "待查";
                if (review.Target > 0 && review.Count < review.Target) Label += " · 少打";
                if (review.Target > 0 && review.Count > review.Target) Label += " · 多打";
                if (review.Uneven) Label += " · 位置偏";
                if (review.ConflictingWidths != null)
                    Label += " · 宽度不符";
                if (review.ThinSeams) Label += " · 检查微缝";
            }

            public void Dispose()
            {
                foreach (Curve curve in Curves) curve.Dispose();
                if (Blocker != null) Blocker.Dispose();
            }
        }

        static UncutHighlight()
        {
            RhinoDoc.CloseDocument += (sender, e) => Clear(e.DocumentSerialNumber);
            RhinoDoc.AddRhinoObject += ObjectChanged;
            RhinoDoc.DeleteRhinoObject += ObjectChanged;
            RhinoDoc.UndeleteRhinoObject += ObjectChanged;
            RhinoDoc.ModifyObjectAttributes += (sender, e) =>
            {
                if (e.Document != null) InvalidateNear(e.Document, e.RhinoObject);
            };
        }

        private UncutHighlight(uint documentId, IEnumerable<PartReview> review, bool rejected)
        {
            this.documentId = documentId;
            parts = review.Select(part => new HighlightedPart(part, rejected)).ToList();
        }

        internal static void Show(RhinoDoc doc, List<Curve[]> parts)
        {
            Show(doc, parts.Select(curves => new PartReview { Boundaries = curves }).ToList());
        }

        internal static void Show(RhinoDoc doc, List<PartReview> parts)
        {
            Show(doc, parts, Active);
        }

        internal static void ShowRejected(RhinoDoc doc, List<Curve[]> parts)
        {
            Show(doc, parts.Select(curves => new PartReview { Boundaries = curves }), Rejected);
        }

        private static void Show(RhinoDoc doc, IEnumerable<PartReview> parts, Dictionary<uint, UncutHighlight> overlays)
        {
            uint id = doc.RuntimeSerialNumber;
            Clear(id, overlays);
            var display = new UncutHighlight(id, parts, overlays == Rejected);
            if (display.parts.Count != 0)
            {
                overlays.Add(id, display);
                display.Enabled = true;
                Click.Enabled = true;
            }
            if (doc.Views.RedrawEnabled) doc.Views.Redraw();
        }

        internal static void Clear(RhinoDoc doc)
        {
            Clear(doc.RuntimeSerialNumber);
            doc.Views.Redraw();
        }

        private static void ObjectChanged(object sender, RhinoObjectEventArgs e)
        {
            RhinoDoc doc = sender as RhinoDoc;
            if (doc == null && e.TheObject != null) doc = e.TheObject.Document;
            if (doc != null) InvalidateNear(doc, e.TheObject);
        }

        private static void InvalidateNear(RhinoDoc doc, RhinoObject obj)
        {
            InvalidateNear(doc, obj, Active);
            InvalidateNear(doc, obj, Rejected);
        }

        private static void InvalidateNear(RhinoDoc doc, RhinoObject obj, Dictionary<uint, UncutHighlight> overlays)
        {
            UncutHighlight display;
            if (!overlays.TryGetValue(doc.RuntimeSerialNumber, out display) || obj == null || obj.Geometry == null) return;
            BoundingBox affected = obj.Geometry.GetBoundingBox(false);
            if (!affected.IsValid)
            {
                if (obj is InstanceObject) Clear(doc.RuntimeSerialNumber, overlays);
                return;
            }
            affected.Inflate(RhinoMath.UnitScale(UnitSystem.Millimeters, doc.ModelUnitSystem));
            for (int i = display.parts.Count - 1; i >= 0; i--)
            {
                HighlightedPart part = display.parts[i];
                if (!BoundingBox.Intersection(affected, part.Bounds).IsValid &&
                    (part.Blocker == null || !BoundingBox.Intersection(affected, part.Blocker.GetBoundingBox(true)).IsValid))
                    continue;
                part.Dispose();
                display.parts.RemoveAt(i);
            }
            if (display.parts.Count == 0) Clear(doc.RuntimeSerialNumber, overlays);
        }

        private static void Clear(uint documentId)
        {
            Clear(documentId, Active);
            Clear(documentId, Rejected);
        }

        private static void Clear(uint documentId, Dictionary<uint, UncutHighlight> overlays)
        {
            UncutHighlight display;
            if (!overlays.TryGetValue(documentId, out display)) return;
            overlays.Remove(documentId);
            display.Dispose();
            if (Active.Count == 0 && Rejected.Count == 0) Click.Enabled = false;
        }

        private sealed class DismissClick : MouseCallback
        {
            protected override void OnMouseDown(MouseCallbackEventArgs e)
            {
                if (e.MouseButton != MouseButton.Left || e.CtrlKeyDown || e.ShiftKeyDown ||
                    e.View == null || e.View.Document == null || Command.InCommand()) return;
                if (DismissAt(e.View, e.ViewportPoint)) e.Cancel = true;
            }
        }

        internal static bool DismissAt(RhinoView view, System.Drawing.Point location)
        {
            return DismissAt(view, location, Rejected) || DismissAt(view, location, Active);
        }

        private static bool DismissAt(RhinoView view, System.Drawing.Point location,
            Dictionary<uint, UncutHighlight> overlays)
        {
            UncutHighlight display;
            uint id = view.Document.RuntimeSerialNumber;
            if (!overlays.TryGetValue(id, out display)) return false;
            var viewport = view.ActiveViewport;
            var pixel = new Point2d(location.X, location.Y);
            Line ray;
            if (!viewport.GetFrustumLine(location.X, location.Y, out ray)) return false;
            int hit = -1;
            double bestDistance = 6, bestDepth = double.PositiveInfinity;
            using (var sight = new LineCurve(ray))
            using (var pick = new PickContext { View = view, PickStyle = PickStyle.PointPick })
            {
                pick.SetPickTransform(viewport.GetPickTransform(new Rectangle(location.X - 6, location.Y - 6, 12, 12)));
                pick.UpdateClippingPlanes();
                for (int i = 0; i < display.parts.Count; i++)
                {
                    HighlightedPart part = display.parts[i];
                    if (pixel.DistanceTo(viewport.WorldToClient(part.Bounds.Center)) <= 8)
                    {
                        hit = i;
                        break;
                    }
                    bool inside;
                    if (!pick.PickFrustumTest(part.Bounds, out inside)) continue;
                    foreach (Curve curve in part.Curves)
                    {
                        Point3d onCurve, onSight;
                        if (!curve.ClosestPoints(sight, out onCurve, out onSight)) continue;
                        double distance = pixel.DistanceTo(viewport.WorldToClient(onCurve));
                        double depth = ray.ClosestParameter(onSight);
                        if (distance > bestDistance || (distance == bestDistance && depth >= bestDepth)) continue;
                        hit = i;
                        bestDistance = distance;
                        bestDepth = depth;
                    }
                }
            }
            if (hit < 0) return false;
            display.parts[hit].Dispose();
            display.parts.RemoveAt(hit);
            if (display.parts.Count == 0) Clear(id, overlays);
            view.Document.Views.Redraw();
            return true;
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            if (e.RhinoDoc == null || e.RhinoDoc.RuntimeSerialNumber != documentId) return;
            foreach (HighlightedPart part in parts)
            {
                foreach (Curve curve in part.Curves)
                {
                    e.Display.DrawCurve(curve, EdgeColor, 5);
                    e.Display.DrawCurve(curve, HighlightColor, 3);
                }
                if (part.Blocker != null) e.Display.DrawCurve(part.Blocker, Color.OrangeRed, 3);
                if (part.BlockedPoint.IsValid) e.Display.DrawPoint(part.BlockedPoint, PointStyle.Simple, 7f, Color.OrangeRed);
                e.Display.DrawDot(part.Bounds.Center, part.Label, EdgeColor, Color.White);
            }
        }

        public void Dispose()
        {
            Enabled = false;
            foreach (HighlightedPart part in parts) part.Dispose();
        }
    }

    [Guid("8792b774-e23e-4ba5-bb3a-d7ae0753f19c")]
    public sealed class WoodDieNodeClearHighlightCommand : Command
    {
        public override string EnglishName { get { return "WoodDieNodeClearHighlight"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            UncutHighlight.Clear(doc);
            return Result.Success;
        }
    }
}
