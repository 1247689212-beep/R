using System;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
#if !WOODNEST_SUITE
[assembly: Guid("1155f63f-360b-4768-9627-d949682246d9")]
[assembly: System.Reflection.AssemblyVersion("1.17.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.17.0.0")]
[assembly: System.Reflection.AssemblyTitle("WoodFilletR13")]
[assembly: System.Reflection.AssemblyDescription("Wooden assembly slot rounding for Rhino 7 and Rhino 8 on Windows")]
[assembly: System.Reflection.AssemblyProduct("WoodFilletR13")]
[assembly: System.Reflection.AssemblyCompany("WoodFillet")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName=".NET Framework 4.8")]
[assembly: ComVisible(false)]
#endif
namespace WoodFilletR13 {
#if !WOODNEST_SUITE
 public sealed class WoodFilletPlugin : Rhino.PlugIns.PlugIn {}
#endif
 [Guid("6c8a2114-6163-4444-a879-cb02bd09d32a")]
 [CommandStyle(Style.ScriptRunner)]
 public sealed partial class WoodFilletCommand : Command {
  public override string EnglishName { get { return "WoodFilletR13"; } }
  static Curve Slot(RhinoDoc doc, Plane p, double w, double h, double r, bool notched) {
   double tol=doc.ModelAbsoluteTolerance;
   if(!notched && (w<2*r-tol || h<2*r-tol))throw new GeometryIssue("直卡口尺寸不足，指定圆角半径无法容纳。",p.Origin);
   if(!notched) {
    double originalW=w,originalH=h;
    if(Math.Abs(w-2*r)<=tol)w=2*r;
    if(Math.Abs(h-2*r)<=tol)h=2*r;
    // Remove only sub-tolerance residual edges; keep the original center.
    p.Origin=p.PointAt((originalW-w)/2,(originalH-h)/2);
   }
   if(!notched && w==2*r) {
    // Exact capsule: avoid coincident fillets and zero-length end lines.
    if(h==w)return new Circle(new Plane(p.PointAt(r,r),p.XAxis,p.YAxis),r).ToNurbsCurve();
    var capsule=new PolyCurve();
    capsule.Append(new ArcCurve(new Arc(p.PointAt(0,r),p.PointAt(r,0),p.PointAt(w,r))));
    capsule.Append(new LineCurve(p.PointAt(w,r),p.PointAt(w,h-r)));
    capsule.Append(new ArcCurve(new Arc(p.PointAt(w,h-r),p.PointAt(r,h),p.PointAt(0,h-r))));
    capsule.Append(new LineCurve(p.PointAt(0,h-r),p.PointAt(0,r)));
    if(capsule.IsValid && capsule.IsClosed)return capsule;
    capsule.Dispose();return null;
   }
   if(notched) {
    // End notches: radius r=0.5mm, depth r/2=0.25mm.
    // Circle centers lie r-depth outside each end of the slot.
    double d=r/2, a=Math.Sqrt(r*r-(r-d)*(r-d)), m=w/2;
    double k=r*(1-1/Math.Sqrt(2));
    var result=new PolyCurve();
    Action<double,double,double,double> line=(x1,y1,x2,y2)=>result.Append(new LineCurve(p.PointAt(x1,y1),p.PointAt(x2,y2)));
    Action<double,double,double,double,double,double> arc=(x1,y1,xm,ym,x2,y2)=>result.Append(new ArcCurve(new Arc(p.PointAt(x1,y1),p.PointAt(xm,ym),p.PointAt(x2,y2))));
    line(r,0,m-a,0); arc(m-a,0,m,d,m+a,0); line(m+a,0,w-r,0);
    arc(w-r,0,w-k,k,w,r); line(w,r,w,h-r);
    arc(w,h-r,w-k,h-k,w-r,h);
    line(w-r,h,m+a,h); arc(m+a,h,m,h-d,m-a,h); line(m-a,h,r,h);
    arc(r,h,k,h-k,0,h-r); line(0,h-r,0,r); arc(0,r,k,k,r,0);
    if(result.IsValid && result.IsClosed)return result;
    result.Dispose();return null;
   }
   // Explicit quarter circles avoid the generic fillet solver's degenerate
   // corner cases. Zero-length tangent lines are omitted, never exported.
   var rounded=new PolyCurve();double inset=r*(1-1/Math.Sqrt(2));
   Action<double,double,double,double> edge=(x1,y1,x2,y2)=>{
    var a=p.PointAt(x1,y1);var b=p.PointAt(x2,y2);
    if(a.DistanceTo(b)>tol)using(var line=new LineCurve(a,b))if(!rounded.Append(line))throw new InvalidOperationException("直卡口边线连接失败。");
   };
   Action<double,double,double,double,double,double> corner=(x1,y1,xm,ym,x2,y2)=>{
    using(var arc=new ArcCurve(new Arc(p.PointAt(x1,y1),p.PointAt(xm,ym),p.PointAt(x2,y2))))
     if(!rounded.Append(arc))throw new InvalidOperationException("直卡口圆角连接失败。");
   };
   try {
    edge(r,0,w-r,0);corner(w-r,0,w-inset,inset,w,r);
    edge(w,r,w,h-r);corner(w,h-r,w-inset,h-inset,w-r,h);
    edge(w-r,h,r,h);corner(r,h,inset,h-inset,0,h-r);
    edge(0,h-r,0,r);corner(0,r,inset,inset,r,0);
    if(rounded.IsValid && rounded.IsClosed)return rounded;
    rounded.Dispose();return null;
   }catch{rounded.Dispose();throw;}
  }
  static int Match(double value,double scale) {
   double[] specs={2,2.5,3,4};
   for(int i=0;i<4;i++)if(Math.Abs(value/scale-specs[i])<=0.08)return i;
   return -1;
  }
  protected override Result RunCommand(RhinoDoc doc,RunMode mode) {return RunOptimized(doc,mode,ProcessingSettings.Automatic);}
 }
}

