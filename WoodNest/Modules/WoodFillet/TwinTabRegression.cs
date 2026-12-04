using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static Curve TwinTabExample(double depth,double gap,double s,bool partial) {
   var points=new List<Point3d>();foreach(var xy in new double[][]{new double[]{0,0},new double[]{24,0},new double[]{24,12},new double[]{20,12},new double[]{20,12+depth},new double[]{20-depth,12+depth},new double[]{20-depth,12},new double[]{20-depth-gap,12},new double[]{20-depth-gap,12+depth},new double[]{20-2*depth-gap,12+depth},new double[]{20-2*depth-gap,12},new double[]{0,12}})points.Add(new Point3d(xy[0]*s,xy[1]*s,0));
   if(!partial){points.Add(points[0]);return new PolylineCurve(points);}
   int n=points.Count;var before=new double[n];var after=new double[n];double radius=(depth==2?.5:depth==3?.7:1)*s;
   before[4]=(depth==2.5?.7*s:radius);after[4]=(depth==2.5?.3*s:radius);
   before[9]=(depth==2.5?.3*s:radius);after[9]=(depth==2.5?.7*s:radius);
   var output=new PolyCurve();
   for(int i=0;i<n;i++) {
    int previous=(i+n-1)%n,next=(i+1)%n;var a=points[i]-points[previous];var b=points[next]-points[i];a.Unitize();b.Unitize();
    var start=points[i]-a*before[i];var end=points[i]+b*after[i];
    if(before[i]>0) {
     if(depth==2.5)using(var cut=new LineCurve(start,end))output.Append(cut);
     else {var center=points[i]-a*radius+b*radius;var v=(start-center)+(end-center);v.Unitize();using(var arc=new ArcCurve(new Arc(start,center+v*radius,end)))output.Append(arc);}
    }
    using(var edge=new LineCurve(end,points[next]-b*before[next]))output.Append(edge);
   }return output;
  }
  static void TwinTabRegression(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double depth in new double[]{2,2.5,3,4})foreach(double gap in new double[]{2,2.5,3,4})foreach(double degrees in new double[]{0,37,90})foreach(bool reverse in new bool[]{false,true})foreach(bool partial in new bool[]{false,true}) {
    string name="成对凸台优先 深"+depth+"/间距"+gap+"/角度"+degrees+"/反向"+reverse+"/部分完成"+partial;
    using(var input=TwinTabExample(depth,gap,s,partial))try {
     var transform=Transform.Rotation(degrees*Math.PI/180,Vector3d.ZAxis,Point3d.Origin);input.Transform(transform);if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("凸台没有加工。");ValidateOutput(result.Curve,s,tol);
      using(var local=result.Curve.DuplicateCurve()) {
       Transform inverse;transform.TryGetInverse(out inverse);local.Transform(inverse);var parts=new List<Curve>();
       try {
        ProfileParts(local,parts);int arcs=0,cuts=0;bool root=false;
        var rootA=new Point3d((20-depth)*s,12*s,0);var rootB=new Point3d((20-depth-gap)*s,12*s,0);
        foreach(var p in parts) {
         if(p.IsLinear(tol)) {
          if((p.PointAtStart.DistanceTo(rootA)<=tol && p.PointAtEnd.DistanceTo(rootB)<=tol) || (p.PointAtStart.DistanceTo(rootB)<=tol && p.PointAtEnd.DistanceTo(rootA)<=tol))root=true;
          if(Math.Abs(p.GetLength()-Math.Sqrt(.58)*s)<=tol)cuts++;
         }
         Arc arc;if(p.TryGetArc(out arc,tol)) {
          double radius=(depth==2?.5:depth==3?.7:1)*s;
          if(depth==2.5 || Math.Abs(arc.Radius-radius)>tol || Math.Abs(arc.Angle-Math.PI/2)>1e-6
           || Math.Abs(arc.Center.Y-((12+depth)*s-radius))>tol)throw new Exception("出现定位弧或凸台外角位置/半径错误。");arcs++;
         }
        }
        if(!root)throw new Exception("两凸台间的根部间距或端点被改变。");
        if(depth==2.5?cuts!=4:arcs!=4)throw new Exception("未完成四个凸台外角。");
       }finally{foreach(var p in parts)p.Dispose();}
      }
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("凸台结果被再次作为U槽处理。");
     }
     passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
  }
 }
}
