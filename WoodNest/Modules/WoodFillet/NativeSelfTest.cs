using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Commands;
using Rhino.Geometry;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static PolyCurve TestBend(double w,double s) {
   var result=new PolyCurve();
   var a=NurbsCurve.Create(false,3,new Point3d[]{new Point3d(0,0,0),new Point3d(20*s,3*s,0),new Point3d(40*s,3*s,0),new Point3d(60*s,0,0)});
   var b=NurbsCurve.Create(false,3,new Point3d[]{new Point3d(60*s,-w*s,0),new Point3d(40*s,(3-w)*s,0),new Point3d(20*s,(3-w)*s,0),new Point3d(0,-w*s,0)});
   using(a)using(b) {
    result.Append(a);using(var line=new LineCurve(a.PointAtEnd,b.PointAtStart))result.Append(line);
    result.Append(b);using(var line=new LineCurve(b.PointAtEnd,a.PointAtStart))result.Append(line);
   }return result;
  }
  static PolyCurve TestBoard(double depth,double s,bool partial,bool mixed) {
   var result=new PolyCurve();
   var points=new List<Point3d>{new Point3d(mixed?2*s:0,0,0),new Point3d(20*s,0,0),new Point3d(20*s,8*s,0),new Point3d((20+depth)*s,8*s,0)};
   double front=depth==2.5?0.3:depth==2?0.5:depth==3?0.7:1;
   double side=depth==2.5?0.7:front;
   if(partial)points.Add(new Point3d((20+depth)*s,(14-front)*s,0));else points.Add(new Point3d((20+depth)*s,14*s,0));
   for(int i=0;i<points.Count-1;i++)using(var line=new LineCurve(points[i],points[i+1]))result.Append(line);
   Point3d last=points[points.Count-1];
   if(partial) {
    var end=new Point3d((20+depth-side)*s,14*s,0);
    if(depth==2.5)using(var line=new LineCurve(last,end))result.Append(line);
    else {
     var middle=new Point3d((20+depth-side+side/Math.Sqrt(2))*s,(14-front+front/Math.Sqrt(2))*s,0);
     using(var arc=new ArcCurve(new Arc(last,middle,end)))result.Append(arc);
    }last=end;
   }
   foreach(var point in new Point3d[]{new Point3d(20*s,14*s,0),new Point3d(20*s,20*s,0),new Point3d(0,20*s,0),new Point3d(0,mixed?2*s:0,0)}) {
    using(var line=new LineCurve(last,point))result.Append(line);last=point;
   }
   if(mixed)using(var arc=new ArcCurve(new Arc(last,new Point3d((2-Math.Sqrt(2))*s,(2-Math.Sqrt(2))*s,0),points[0])))result.Append(arc);
   return result;
  }
  static PolyCurve TestPartialBend(double width,double s) {
   double r=0.9*s,w=width*s,k=r/Math.Sqrt(2);var result=new PolyCurve();
   using(var a=NurbsCurve.Create(false,3,new Point3d[]{new Point3d(r,0,0),new Point3d(20*s,0,0),new Point3d(40*s,3*s,0),new Point3d(60*s,0,0)}))
    result.Append(a);
   using(var line=new LineCurve(new Point3d(60*s,0,0),new Point3d(60*s,-w,0)))result.Append(line);
   using(var b=NurbsCurve.Create(false,3,new Point3d[]{new Point3d(60*s,-w,0),new Point3d(40*s,3*s-w,0),new Point3d(20*s,-w,0),new Point3d(r,-w,0)}))
    result.Append(b);
   using(var arc=new ArcCurve(new Arc(new Point3d(r,-w,0),new Point3d(r-k,-w+r-k,0),new Point3d(0,-w+r,0))))result.Append(arc);
   using(var line=new LineCurve(new Point3d(0,-w+r,0),new Point3d(0,-r,0)))result.Append(line);
   using(var arc=new ArcCurve(new Arc(new Point3d(0,-r,0),new Point3d(r-k,-r+k,0),new Point3d(r,0,0))))result.Append(arc);
   return result;
  }
  static PolylineCurve TestCross(double w,double s) {
   var list=new List<Point3d>();foreach(var p in new double[][]{new double[]{0,0},new double[]{20,0},new double[]{20,8},new double[]{16,8},new double[]{16,8+w},new double[]{20,8+w},new double[]{20,20},new double[]{0,20},new double[]{0,0}})list.Add(new Point3d(p[0]*s,p[1]*s,0));
   return new PolylineCurve(list);
  }
  static Curve TestBranch(double width,double s,bool cross,bool partial) {
   double w=width;double[][] xy=cross?new double[][]{
    new double[]{4,0},new double[]{4+w,0},new double[]{4+w,4},new double[]{8+w,4},new double[]{8+w,4+w},new double[]{4+w,4+w},
    new double[]{4+w,8+w},new double[]{4,8+w},new double[]{4,4+w},new double[]{0,4+w},new double[]{0,4},new double[]{4,4}
   }:new double[][]{
    new double[]{4,0},new double[]{4+w,0},new double[]{4+w,4},new double[]{8+w,4},new double[]{8+w,4+w},new double[]{4+w,4+w},new double[]{4+w,8+w},new double[]{4,8+w}
   };
   var points=new List<Point3d>();foreach(var p in xy)points.Add(new Point3d(p[0]*s,p[1]*s,0));
   if(!partial){points.Add(points[0]);return new PolylineCurve(points);}
   double r=(width==2?0.9:1.2)*s;var before=points[0]-points[points.Count-1];before.Unitize();var after=points[1]-points[0];after.Unitize();
   var start=points[0]-before*r;var end=points[0]+after*r;var center=points[0]-before*r+after*r;var mid=(start-center)+(end-center);mid.Unitize();
   var result=new PolyCurve();using(var arc=new ArcCurve(new Arc(start,center+mid*r,end)))result.Append(arc);
   Point3d last=end;for(int i=1;i<points.Count;i++){using(var line=new LineCurve(last,points[i]))result.Append(line);last=points[i];}
   using(var line=new LineCurve(last,start))result.Append(line);return result;
  }
  static void SelfTestHoles(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double diameter in new double[]{2,3})foreach(int format in new int[]{0,1,2})foreach(bool reverse in new bool[]{false,true}) {
    string name="螺丝孔直径"+diameter+"/曲线类型"+format+"/反向"+reverse;
    Curve input=null;
    try {
     var plane=new Plane(new Point3d(11*s,-7*s,5*s),new Vector3d(1,2,3));
     var circle=new Circle(plane,diameter*s/2);
     if(format==0)input=new ArcCurve(circle);
     else if(format==1)input=circle.ToNurbsCurve();
     else {
      var poly=new PolyCurve();for(int i=0;i<4;i++)using(var arc=new ArcCurve(new Arc(circle.PointAt(i*Math.PI/2),circle.PointAt((i+0.5)*Math.PI/2),circle.PointAt((i+1)*Math.PI/2))))poly.Append(arc);
      input=poly;
     }
     if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("应缩孔但被跳过："+result.Note);
      Circle actual;
      if(!TryScrewHoleCircle(result.Curve,1e-6*s,out actual))throw new Exception("缩孔结果不是正圆。");
      double target=(diameter==2?1.55:2.55)*s;
      if(Math.Abs(actual.Diameter-target)>1e-6*s || actual.Center.DistanceTo(circle.Center)>1e-6*s
       || Math.Abs(Math.Abs(actual.Plane.Normal*plane.Normal)-1)>1e-10)throw new Exception("目标直径/圆心/所在平面不正确。");
      double factor=target/(diameter*s);
      var expectedStart=circle.Center+(input.PointAtStart-circle.Center)*factor;
      if(result.Curve.PointAtStart.DistanceTo(expectedStart)>1e-6*s || result.Curve.TangentAtStart*input.TangentAtStart<1-1e-10)
       throw new Exception("接缝起点或曲线方向未保留。");
      Circle unchanged;
      if(!TryScrewHoleCircle(input,1e-6*s,out unchanged) || Math.Abs(unchanged.Diameter-diameter*s)>1e-6*s)
       throw new Exception("源曲线被修改。");
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("目标孔被再次缩小。");
      ValidateOutput(result.Curve,s,tol);
     }
     passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
    finally{if(input!=null)input.Dispose();}
   }
   foreach(double diameter in new double[]{1.55,2.55,4,2.02,3.02}) {
    try {
     using(var input=new ArcCurve(new Circle(Plane.WorldXY,diameter*s/2)))
     using(var result=ProcessGeometry(doc,input,s))if(result.Curve!=null)throw new Exception("无须处理的直径被修改。");
     passed++;log.AppendLine("PASS 跳过圆孔直径"+diameter);
    }catch(Exception e){failed++;log.AppendLine("FAIL 跳过圆孔"+diameter+"："+e.Message);}
   }
   foreach(double minor in new double[]{1.7,1.99998}) {
    try {
     using(var input=new Ellipse(Plane.WorldXY,s,minor*s/2).ToNurbsCurve())
     using(var result=ProcessGeometry(doc,input,s))if(result.Curve!=null)throw new Exception("椭圆被误当正圆缩孔。");
     passed++;log.AppendLine("PASS 跳过椭圆2×"+minor);
    }catch(Exception e){failed++;log.AppendLine("FAIL 椭圆："+e.Message);}
   }
  }
  internal static Result SelfTest(RhinoDoc doc) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem);if(s<=0)return Result.Failure;
   int passed=0,failed=0;double expectedBranchRadius=0;int expectedBranchArcs=0;
   var log=new StringBuilder();log.AppendLine("WoodFillet "+Version+" Rhino原生几何自检（不写入模型对象）");
   Action<string,Curve,bool> check=(name,input,expectChange)=>{
    using(input) {
     try {
      using(var result=ProcessGeometry(doc,input,s)) {
       if(expectChange && result.Curve==null)throw new Exception("应加工但被跳过："+result.Note);
       if(!expectChange && result.Curve!=null)throw new Exception("应跳过的普通外框被加工。");
       if(result.Curve!=null) {
        ValidateOutput(result.Curve,s,doc.ModelAbsoluteTolerance);
        if(expectedBranchRadius>0) {
         var pieces=new List<Curve>();try {
          ProfileParts(result.Curve,pieces);int count=0;
          foreach(var piece in pieces){Arc arc;if(piece.TryGetArc(out arc,doc.ModelAbsoluteTolerance)){count++;if(Math.Abs(arc.Radius-expectedBranchRadius)>doc.ModelAbsoluteTolerance)throw new Exception("等宽分支圆角半径不匹配。");}}
          if(count!=expectedBranchArcs)throw new Exception("等宽分支圆角数量不匹配。");
         }finally{foreach(var piece in pieces)piece.Dispose();}
        }
        using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("再次执行产生了重复加工。");
       }
      }
      passed++;log.AppendLine("PASS "+name);
     }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
    }
   };
   foreach(double width in new double[]{2,2.5,3})foreach(double degrees in new double[]{0,37,90})foreach(bool reverse in new bool[]{false,true}) {
    var c=TestBend(width,s);c.Transform(Transform.Rotation(degrees*Math.PI/180,Vector3d.ZAxis,Point3d.Origin));if(reverse)c.Reverse();
    check("弯曲"+width+"mm/"+degrees+"度/反向"+reverse,c,true);
   }
   foreach(double width in new double[]{2,2.5,3})foreach(bool shift in new bool[]{false,true}) {
    using(var source=TestBend(width,s)) {
     var nurbs=source.ToNurbsCurve();
     if(shift)nurbs.ChangeClosedCurveSeam(nurbs.Domain.ParameterAt(0.31));
     check("整条NURBS弯曲槽"+width+"/移动接缝"+shift,nurbs,true);
    }
   }
   foreach(double width in new double[]{2,2.5,3,4}) {
    var nurbs=new Rectangle3d(Plane.WorldXY,width*s,10*s).ToNurbsCurve();
    nurbs.ChangeClosedCurveSeam(nurbs.Domain.ParameterAt(0.125));
    check("接缝位于边中部的矩形槽"+width,nurbs,true);
   }
   check("普通外框应跳过",new Rectangle3d(Plane.WorldXY,40*s,20*s).ToNurbsCurve(),false);
   foreach(double depth in new double[]{2,2.5,3,4}) {
    check("凸台"+depth,TestBoard(depth,s,false,false),true);
    check("混合曲线凸台"+depth,TestBoard(depth,s,false,true),true);
    check("单端已加工凸台"+depth,TestBoard(depth,s,true,true),true);
    check("独立矩形槽"+depth,new Rectangle3d(Plane.WorldXY,depth*s,10*s).ToNurbsCurve(),true);
   }
   foreach(double width in new double[]{2,2.5,3})check("一端已完成R0.9弯曲槽"+width,TestPartialBend(width,s),true);
   foreach(double width in new double[]{2,2.5,3,4,2.8,3.8})check("交叉U槽"+width,TestCross(width,s),true);
   try {
    using(var a=new LineCurve(new Point3d(0,0,0),new Point3d(10*s,0,0)))
    using(var b=new LineCurve(a.PointAtEnd,a.PointAtStart))if(!InputPipeline.Duplicate(a,b,doc.ModelAbsoluteTolerance))throw new Exception("反向重复线未识别。");
    passed++;log.AppendLine("PASS 反向重复线识别");
   }catch(Exception e){failed++;log.AppendLine("FAIL 重复线："+e.Message);}
   var gapSources=new List<SourceCurve>();
   try {
    var points=new Point3d[]{Point3d.Origin,new Point3d(10*s,0,0),new Point3d(10*s,2*s,0),new Point3d(0,2*s,0)};
    for(int i=0;i<4;i++)gapSources.Add(new SourceCurve{Curve=new LineCurve(points[i],i==3?new Point3d(0,doc.ModelAbsoluteTolerance*0.5,0):points[i+1])});
    var groups=InputPipeline.Group(gapSources,doc.ModelAbsoluteTolerance,()=>{});
    if(groups.Count!=1 || groups[0].Error!=null || groups[0].Repaired!=1)throw new Exception("公差内接缝分组失败。");
    var curves=new List<Curve>();foreach(var item in gapSources)curves.Add(item.Curve);
    var joined=Curve.JoinCurves(curves,doc.ModelAbsoluteTolerance);
    try {
     if(joined.Length!=1 || !joined[0].IsClosed)throw new Exception("接缝修复未闭合。");
     using(var result=ProcessGeometry(doc,joined[0],s))if(result.Curve==null)throw new Exception("修复后未能识别直槽。");
    }finally{foreach(var c in joined)c.Dispose();}
    passed++;log.AppendLine("PASS 公差内断口、直角保持及闭合加工");
   }catch(Exception e){failed++;log.AppendLine("FAIL 接缝："+e.Message);}
   finally{foreach(var item in gapSources)item.Dispose();}
   foreach(double width in new double[]{2,3,4})foreach(bool cross in new bool[]{false,true}) {
    expectedBranchRadius=(width==2?0.9:1.2)*s;expectedBranchArcs=cross?8:6;
    foreach(double degrees in new double[]{0,37,90,180})foreach(bool reverse in new bool[]{false,true}) {
     var shape=TestBranch(width,s,cross,false);shape.Transform(Transform.Rotation(degrees*Math.PI/180,Vector3d.ZAxis,Point3d.Origin));if(reverse)shape.Reverse();
     check("等宽"+(cross?"十字":"T")+width+"/"+degrees+"/反向"+reverse,shape,true);
    }
    check("等宽部分已加工"+(cross?"十字":"T")+width,TestBranch(width,s,cross,true),true);
   }
   expectedBranchRadius=0;
   SelfTestHoles(doc,log,ref passed,ref failed);
   RectangleRegression(doc,log,ref passed,ref failed);
   FeatureRegression(doc,log,ref passed,ref failed);
   TwinTabRegression(doc,log,ref passed,ref failed);
   DecisionRegression(doc,log,ref passed,ref failed);
   FourPresetRegression(doc,log,ref passed,ref failed);
   log.AppendLine(string.Format("合计：通过{0}，失败{1}。此自检使用当前Rhino原生几何内核；不覆盖归档层/恢复/导出操作。",passed,failed));
   LastReport=log.ToString();RhinoApp.WriteLine(LastReport);return failed==0?Result.Success:Result.Failure;
  }
 }
 [System.Runtime.InteropServices.Guid("ba216819-eeac-4545-bf93-8da6091cfd91")]
 public sealed class WoodFilletSelfTestCommand : Command {
  public override string EnglishName{get{return "WoodFilletSelfTest";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.SelfTest(doc);}
 }
}
