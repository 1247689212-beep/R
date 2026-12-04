using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static bool TangentMatch(Vector3d a,Vector3d b) {
   return a.Unitize() && b.Unitize() && a*b>=Math.Cos(Math.PI/360.0);
  }
  static bool SmoothLoop(IList<Curve> parts,double tol) {
   for(int i=0;i<parts.Count;i++) {
    var a=parts[i];var b=parts[(i+1)%parts.Count];
    if(a.PointAtEnd.DistanceTo(b.PointAtStart)>tol || !TangentMatch(a.TangentAtEnd,b.TangentAtStart))return false;
    double t;
    if(a.GetNextDiscontinuity(Continuity.G1_continuous,a.Domain.T0,a.Domain.T1,out t))return false;
   }
   return true;
  }
  static void ProfileParts(Curve c,List<Curve> output) {
   // Split(IEnumerable) on a CLOSED curve may wrap the first and last
   // pieces into one open PolyCurve. Split polylines explicitly and recurse
   // into every returned piece instead of treating it as one side.
   Polyline polyline;
   if(c.TryGetPolyline(out polyline)) {
    for(int i=0;i<polyline.Count-1;i++)output.Add(new LineCurve(polyline[i],polyline[i+1]));
    return;
   }
   var pc=c as PolyCurve;
   if(pc!=null) {
    var segments=pc.DuplicateSegments();
    try{foreach(var segment in segments)ProfileParts(segment,output);}
    finally{foreach(var segment in segments)segment.Dispose();}
    return;
   }
   var cuts=new List<double>();double last=c.Domain.T0,t;
   while(c.GetNextDiscontinuity(Continuity.G1_continuous,last,c.Domain.T1,out t)) {
    if(t<=last || t>=c.Domain.T1)break;
    cuts.Add(t);last=t;
   }
   if(cuts.Count==0){output.Add(c.DuplicateCurve());return;}
   var split=c.Split(cuts);
   if(split==null)throw new InvalidOperationException("弯曲卡口无法拆分端部与侧边。");
   try{foreach(var part in split)ProfileParts(part,output);}
   finally{foreach(var part in split)part.Dispose();}
  }
  static int EndWidth(double length,double scale) {
   int m=Match(length,scale);return m>=0 && m<=2?m:-1;
  }
  static bool FilletArc(Curve c,double scale,double tol) {
   Arc arc;
   return c.TryGetArc(out arc,tol) && Math.Abs(arc.Radius-0.9*scale)<=Math.Max(tol,0.001*scale)
    && arc.Angle>0.1 && arc.Angle<Math.PI;
  }
 }
}
