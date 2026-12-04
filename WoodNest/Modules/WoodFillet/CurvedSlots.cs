using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static double LengthParameter(Curve curve,double length) {
   double t;if(length<=0 || length>=curve.GetLength() || !curve.LengthParameter(length,out t))throw new GeometryIssue("曲肩切角没有足够的原曲线可修剪。",curve.PointAtStart);return t;
  }
  static Point3d ShoulderCorner(Curve shoulder,Line wall,bool before,double tol) {
   Point3d endpoint=before?shoulder.PointAtEnd:shoulder.PointAtStart;var tangent=before?shoulder.TangentAtEnd:shoulder.TangentAtStart;
   var line=new Line(endpoint,endpoint+tangent);double a,b;
   if(!Intersection.LineLine(line,wall,out a,out b) || line.PointAt(a).DistanceTo(wall.PointAt(b))>tol)
    throw new GeometryIssue("曲肩与缩宽侧壁的虚拟交点无法确定。",endpoint);
   return wall.PointAt(b);
  }
  static void AppendBumpWall(PolyCurve output,Point3d virtualStart,Point3d virtualEnd,Point3d start,Point3d end,Vector3d bump,double scale,double depth,double tol) {
   var direction=virtualEnd-virtualStart;double length=direction.Length;direction.Unitize();
   double radius=.5*scale,half=Math.Sqrt(radius*radius-(radius-depth)*(radius-depth));
   double min=(start-virtualStart)*direction+half+2*tol,max=(end-virtualStart)*direction-half-2*tol;
   if(min>max)throw new GeometryIssue("曲肩U槽侧壁不足以容纳入口切角和定位圆弧。",start);
   double center=length/2;if(center<min || center>max)center=(min+max)/2;
   var middle=virtualStart+direction*center;var a=middle-direction*half;var b=middle+direction*half;
   using(var line=new LineCurve(start,a))output.Append(line);
   using(var arc=new ArcCurve(new Arc(a,middle+bump*depth,b))) {
    Arc check;if(!arc.TryGetArc(out check,tol) || Math.Abs(check.Radius-radius)>tol)throw new GeometryIssue("曲肩U槽定位弧半径不正确。",middle);
    output.Append(arc);
   }
   using(var line=new LineCurve(b,end))output.Append(line);
  }
  static EngineResult PlanCurvedSlots(RhinoDoc doc,Curve original,List<Curve> parts,double scale,double slotOffsetMm=0) {
   int n=parts.Count;if(n<6)return null;double tol=doc.ModelAbsoluteTolerance;Plane plane;if(!original.TryGetPlane(out plane,tol))return null;
   double sign=original.ClosedCurveOrientation(plane)==CurveOrientation.Clockwise?-1:1;
   for(int cap=0;cap<n;cap++) {
    int left=(cap+n-1)%n,right=(cap+1)%n,before=(cap+n-2)%n,after=(cap+2)%n;
    var a=parts[left];var b=parts[cap];var c=parts[right];var shoulderA=parts[before];var shoulderB=parts[after];
    if(!a.IsLinear(tol) || !b.IsLinear(tol) || !c.IsLinear(tol) || shoulderA.IsLinear(tol) || shoulderB.IsLinear(tol))continue;
    var across=b.TangentAtStart;
    if(Math.Abs(a.TangentAtStart*across)>1e-7 || a.TangentAtStart*c.TangentAtStart>-.999999 || Math.Abs(a.GetLength()-c.GetLength())>tol)continue;
    if(Vector3d.CrossProduct(a.TangentAtEnd,b.TangentAtStart)*plane.Normal*sign>-.999999
     || Vector3d.CrossProduct(b.TangentAtEnd,c.TangentAtStart)*plane.Normal*sign>-.999999)continue;
    // Require two forward, convex shoulders. Ordinary concave curved steps
    // and sharp hooks are not automatically interpreted as assembly slots.
    if(shoulderA.TangentAtEnd*across<.9 || shoulderB.TangentAtStart*across<.9)continue;
    int kind=Match(b.GetLength(),scale);bool reduced=false;
    if(kind<0 && Math.Abs(b.GetLength()/scale-2.8)<=.08){kind=2;reduced=true;}
    if(kind<0 && Math.Abs(b.GetLength()/scale-3.8)<=.08){kind=3;reduced=true;}
    if(kind<0)continue;
    double shift=(kind>=2 && !reduced?.1*scale:0)-slotOffsetMm*scale/2;
    if(b.GetLength()-2*shift<=2*tol)throw new GeometryIssue("补偿后曲肩凹槽宽度不足。",b.PointAtStart);
    var rootA=a.PointAtEnd+across*shift;var rootB=c.PointAtStart-across*shift;
    var movedA=a.PointAtStart+across*shift;var movedB=c.PointAtEnd-across*shift;
    var cornerA=ShoulderCorner(shoulderA,new Line(movedA,rootA),true,tol);
    var cornerB=ShoulderCorner(shoulderB,new Line(rootB,movedB),false,tol);
    double extensionA=(cornerA-shoulderA.PointAtEnd)*shoulderA.TangentAtEnd;
    double extensionB=(shoulderB.PointAtStart-cornerB)*shoulderB.TangentAtStart;
    double trimA=.3*scale-extensionA,trimB=.3*scale-extensionB;
    double ta=LengthParameter(shoulderA,shoulderA.GetLength()-trimA),tb=LengthParameter(shoulderB,trimB);
    var cutA=cornerA+a.TangentAtStart*(.7*scale);var cutB=cornerB-c.TangentAtEnd*(.7*scale);
    var output=new PolyCurve();
    try {
     for(int i=0;i<n;i++) {
      if(i==before)using(var trimmed=shoulderA.Trim(shoulderA.Domain.T0,ta))output.Append(trimmed);
      else if(i==after)using(var trimmed=shoulderB.Trim(tb,shoulderB.Domain.T1))output.Append(trimmed);
      else if(i==left) {
       using(var cut=new LineCurve(shoulderA.PointAt(ta),cutA))output.Append(cut);
       AppendBumpWall(output,cornerA,rootA,cutA,rootA,across,scale,(kind==0?.15:.25)*scale,tol);
      }else if(i==cap)using(var line=new LineCurve(rootA,rootB))output.Append(line);
      else if(i==right) {
       AppendBumpWall(output,rootB,cornerB,rootB,cutB,-across,scale,(kind==0?.15:.25)*scale,tol);
       using(var cut=new LineCurve(cutB,shoulderB.PointAt(tb)))output.Append(cut);
      }else output.Append(parts[i]);
     }
     ValidateOutput(output,scale,tol);
     double expectedWidth=b.GetLength()-2*shift;
     if(Math.Abs(rootA.DistanceTo(rootB)-expectedWidth)>tol)throw new GeometryIssue("曲肩U槽缩宽尺寸验证失败。",rootA);
     return new EngineResult{Curve=output,Kind="CrossSlot",Note=string.Format("完成：曲肩U槽，槽宽{0:F4}→{1:F4}mm；定位弧R0.5，原曲肩只作局部修剪；入口按切向延长交点沿肩退0.3mm、侧壁退0.7mm。",b.GetLength()/scale,expectedWidth/scale)};
    }catch{output.Dispose();throw;}
   }return null;
  }
 }
}
