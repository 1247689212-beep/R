using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static bool PreserveCircularSlot(Curve curve,string kind,string rule,double scale,double tol) {
   if(kind!="StraightSlot" && (rule==null || !rule.StartsWith("完成：独立直卡口",StringComparison.Ordinal)))return false;
   Circle circle;
   return TryScrewHoleCircle(curve,Math.Min(tol,1e-6*scale),out circle) && Math.Abs(circle.Diameter-2*scale)<=tol;
  }
  static bool TryScrewHoleCircle(Curve curve,double tol,out Circle circle) {
   circle=default(Circle);if(!curve.IsClosed)return false;
   var originalSegments=curve.DuplicateSegments();
   try {
    foreach(var segment in originalSegments)if(segment.IsLinear(tol))return false;
   }finally{foreach(var segment in originalSegments)segment.Dispose();}
   if(curve.TryGetCircle(out circle,tol))return true;
   // Make2D may keep a circle as several arc segments. Rhino 7 does not
   // recognize every such PolyCurve through Curve.TryGetCircle directly.
   using(var nurbs=curve.ToNurbsCurve())if(nurbs!=null && nurbs.TryGetCircle(out circle,tol))return true;
   var parts=new List<Curve>();
   try {
    ProfileParts(curve,parts);double angle=0;bool first=true;
    foreach(var part in parts) {
     Arc arc;if(!part.TryGetArc(out arc,tol))return false;
     if(first){circle=new Circle(arc.Plane,arc.Radius);first=false;}
     else if(arc.Center.DistanceTo(circle.Center)>tol || Math.Abs(arc.Radius-circle.Radius)>tol
      || Math.Abs(Math.Abs(arc.Plane.Normal*circle.Plane.Normal)-1)>1e-10)return false;
     angle+=arc.Angle;
    }
    return !first && Math.Abs(angle-2*Math.PI)*circle.Radius<=tol;
   }finally{foreach(var part in parts)part.Dispose();}
  }
  // Whole closed circles only. A tight circle-recognition tolerance prevents
  // nearby ellipses or faceted holes from being silently rebuilt as circles.
  static EngineResult PlanScrewHole(RhinoDoc doc,Curve original,double scale) {
   double fitTolerance=Math.Min(doc.ModelAbsoluteTolerance,0.000001*scale);
   double sizeTolerance=Math.Max(0.000001*scale,doc.ModelAbsoluteTolerance);
   Circle circle;if(!TryScrewHoleCircle(original,fitTolerance,out circle))return null;
   double diameter=2*circle.Radius;
   foreach(double completed in new double[]{1.55,2.55})
    if(Math.Abs(diameter-completed*scale)<=sizeTolerance)
     return new EngineResult{Completed=true,Note=string.Format("跳过：圆孔直径{0}mm，已是目标尺寸。",completed)};
   double nominal=0,target=0;
   if(Math.Abs(diameter-2*scale)<=sizeTolerance){nominal=2;target=1.55;}
   else if(Math.Abs(diameter-3*scale)<=sizeTolerance){nominal=3;target=2.55;}
   else return new EngineResult{Note=string.Format("跳过：圆孔直径{0:G8}mm，不属于2mm或3mm螺丝孔规则。",diameter/scale)};
   Curve result=original.DuplicateCurve();
   try {
    if(!result.Transform(Transform.Scale(circle.Center,target*scale/diameter)))
     throw new GeometryIssue("螺丝孔等比缩放失败，源孔未修改。",circle.Center);
    Circle check;
    if(!TryScrewHoleCircle(result,fitTolerance,out check) || Math.Abs(2*check.Radius-target*scale)>fitTolerance
     || check.Center.DistanceTo(circle.Center)>fitTolerance)
     throw new GeometryIssue("螺丝孔圆心或直径检查失败，源孔未修改。",circle.Center);
    ValidateOutput(result,scale,doc.ModelAbsoluteTolerance);
    return new EngineResult{Curve=result,Kind="ScrewHole",Note=string.Format("完成：螺丝孔直径{0}mm→{1}mm，保持圆心、平面及曲线方向。",nominal,target)};
   }catch{result.Dispose();throw;}
  }
 }
}
