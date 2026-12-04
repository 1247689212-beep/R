using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static Curve PresetRectangleFixture(Plane plane,double w,double h,double[] radius) {
   var vertices=new Point3d[]{plane.PointAt(0,0),plane.PointAt(w,0),plane.PointAt(w,h),plane.PointAt(0,h)};
   var start=new Point3d[4];var end=new Point3d[4];var middle=new Point3d[4];
   for(int i=0;i<4;i++) {
    var incoming=vertices[i]-vertices[(i+3)%4];var outgoing=vertices[(i+1)%4]-vertices[i];incoming.Unitize();outgoing.Unitize();
    double r=radius[i];start[i]=vertices[i]-incoming*r;end[i]=vertices[i]+outgoing*r;
    var center=vertices[i]-incoming*r+outgoing*r;var diagonal=(start[i]-center)+(end[i]-center);diagonal.Unitize();middle[i]=center+diagonal*r;
   }
   var result=new PolyCurve();
   try {
    for(int i=0;i<4;i++) {
     if(radius[i]>0)using(var arc=new ArcCurve(new Arc(start[i],middle[i],end[i])))if(!result.Append(arc))throw new Exception("fixture arc failed");
     using(var line=new LineCurve(end[i],start[(i+1)%4]))if(!result.Append(line))throw new Exception("fixture line failed");
    }return result;
   }catch{result.Dispose();throw;}
  }
  static void AssertPresetDimensions(Curve curve,Plane plane,double w,double h,double r,double scale,double tol) {
   ValidateOutput(curve,scale,tol);var parts=new List<Curve>();int arcs=0;
   var expected=new Point3d[]{plane.PointAt(r,r),plane.PointAt(w-r,r),plane.PointAt(w-r,h-r),plane.PointAt(r,h-r)};
   var seen=new bool[4];
   try {
    ProfileParts(curve,parts);
    for(int i=0;i<parts.Count;i++) {
     Arc arc;if(!parts[i].TryGetArc(out arc,tol))continue;arcs++;
     if(Math.Abs(arc.Radius-r)>tol || Math.Abs(arc.Angle-Math.PI/2)>1e-6)throw new Exception("四角半径/角度不符。");
     int match=-1;for(int j=0;j<4;j++)if(arc.Center.DistanceTo(expected[j])<=tol)match=j;
     if(match<0 || seen[match])throw new Exception("圆心位置错误或重复。");seen[match]=true;
     if(!TangentMatch(parts[(i+parts.Count-1)%parts.Count].TangentAtEnd,parts[i].TangentAtStart) || !TangentMatch(parts[i].TangentAtEnd,parts[(i+1)%parts.Count].TangentAtStart))throw new Exception("圆角不相切。");
    }
    if(arcs!=4)throw new Exception("未完成四个独立圆角。");
   }finally{foreach(var part in parts)part.Dispose();}
   using(var local=curve.DuplicateCurve()) {
    local.Transform(Transform.PlaneToPlane(plane,Plane.WorldXY));var box=local.GetBoundingBox(true);
    if(Math.Abs(box.Min.X)>tol || Math.Abs(box.Min.Y)>tol || Math.Abs(box.Max.X-w)>tol || Math.Abs(box.Max.Y-h)>tol || Math.Abs(box.Min.Z)>tol || Math.Abs(box.Max.Z)>tol)throw new Exception("外形尺寸或所在平面被改变。");
    if(box.Center.DistanceTo(new Point3d(w/2,h/2,0))>tol)throw new Exception("中心被改变。");
   }
   double perimeter=2*(w+h)-8*r+2*Math.PI*r;
   if(Math.Abs(curve.GetLength()-perimeter)>8*tol)throw new Exception("周长与独立尺寸公式不符。");
  }
  static void FourPresetCase(StringBuilder log,ref int passed,ref int failed,string name,Action action) {
   try{action();passed++;log.AppendLine("PASS "+name);}catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
  }
  static void AssertSamePresetOutcome(RhinoDoc doc,Curve input,double s) {
   string before=CurveFingerprint(input);EngineResult a=null,b=null;string ea=null,eb=null;
   try {
    try{a=ProcessWithPreset(doc,input,s,false);}catch(Exception e){ea=e.Message;}
    try{b=ProcessWithPreset(doc,input,s,true);}catch(Exception e){eb=e.Message;}
    if(ea!=eb)throw new Exception("非目标结构错误结果改变："+ea+" / "+eb);
    if(ea==null) {
     if((a.Curve==null)!=(b.Curve==null) || a.Kind!=b.Kind || a.Completed!=b.Completed || a.Reviews.Count!=b.Reviews.Count)throw new Exception("非目标结构判定改变。");
     if(a.Curve!=null && CurveFingerprint(a.Curve)!=CurveFingerprint(b.Curve))throw new Exception("非目标结构几何改变。");
    }
    if(before!=CurveFingerprint(input))throw new Exception("输入源线改变。");
   }finally{if(a!=null)a.Dispose();if(b!=null)b.Dispose();}
  }
  static void FourPresetRegression(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double height in new double[]{4,6,15})foreach(double width in new double[]{3.94,4,4.06})foreach(bool reverse in new bool[]{false,true})foreach(int format in new int[]{0,1,2}) {
    string name="4mmR0.8原始矩形 "+width+"x"+height+"/反向"+reverse+"/格式"+format;
    FourPresetCase(log,ref passed,ref failed,name,()=>{
     double w=width*s,h=height*s;var plane=new Plane(new Point3d(1128*s,113*s,1.40290835*s),new Vector3d(.13,.21,1));plane.Rotate((format==0?0:format==1?45:87.3)*Math.PI/180,plane.Normal);
     Curve input;
     if(format<2) {
      var raw=new PolylineCurve(new Point3d[]{plane.PointAt(0,0),plane.PointAt(w,0),plane.PointAt(w,h),plane.PointAt(0,h),plane.PointAt(0,0)});
      if(format==1){input=raw.ToNurbsCurve();raw.Dispose();input.ChangeClosedCurveSeam(input.Domain.ParameterAt(.125));}else input=raw;
     }else {
      var poly=new PolyCurve();var p=new Point3d[]{plane.PointAt(0,0),plane.PointAt(w,0),plane.PointAt(w,h),plane.PointAt(0,h)};
      for(int i=0;i<4;i++){var middle=p[i]+(p[(i+1)%4]-p[i])*.53;using(var a=new LineCurve(p[i],middle))using(var b=new LineCurve(middle,p[(i+1)%4])){poly.Append(a);poly.Append(b);}}input=poly;
     }
     using(input) {
      if(reverse)input.Reverse();string before=CurveFingerprint(input);
      using(var result=ProcessWithPreset(doc,input,s,true)) {
       if(result.Curve==null || result.Kind!="StraightSlot")throw new Exception("新规格漏识别。");AssertPresetDimensions(result.Curve,plane,w,h,.8*s,s,tol);
       using(var repeat=ProcessWithPreset(doc,result.Curve,s,true))if(repeat.Curve!=null || !repeat.Completed)throw new Exception("R0.8重复加工或未确认完成。");
       using(var normal=ProcessWithPreset(doc,result.Curve,s,false))if(normal.Curve!=null)throw new Exception("默认模式反向放大已有R0.8。");
      }
      if(before!=CurveFingerprint(input))throw new Exception("输入源线改变。");
     }
    });
   }
   foreach(int rounding in new int[]{0,1,2,3})foreach(bool reverse in new bool[]{false,true})foreach(int format in new int[]{0,1,2}) {
    string name="已有圆角切换R0.8/圆角状态"+rounding+"/反向"+reverse+"/格式"+format;
    FourPresetCase(log,ref passed,ref failed,name,()=>{
     var plane=new Plane(new Point3d(15*s,-7*s,3*s),new Vector3d(.3,-.2,1));plane.Rotate(.73,plane.Normal);
     var radius=rounding==0?new double[]{1.3*s,1.3*s,1.3*s,1.3*s}:rounding==1?new double[]{1.3*s,0,0,0}:rounding==2?new double[]{1.3*s,.8*s,0,.8*s}:new double[]{.8*s,.8*s,.8*s,.8*s};
     Curve input=PresetRectangleFixture(plane,4*s,9*s,radius);
     if(format>0){var nc=input.ToNurbsCurve();input.Dispose();input=nc;input.ChangeClosedCurveSeam(input.Domain.ParameterAt(format==1?.17:.001));}
     using(input) {
      if(reverse)input.Reverse();string before=CurveFingerprint(input);
      using(var result=ProcessWithPreset(doc,input,s,true)) {
       if(rounding==3){if(result.Curve!=null || !result.Completed)throw new Exception("已有四角R0.8应保持。");}
       else{if(result.Curve==null)throw new Exception("已有圆角R1.3未切换/部分圆角未补齐。");AssertPresetDimensions(result.Curve,plane,4*s,9*s,.8*s,s,tol);using(var repeat=ProcessWithPreset(doc,result.Curve,s,true))if(repeat.Curve!=null)throw new Exception("切换后重复加工。");}
      }
      if(before!=CurveFingerprint(input))throw new Exception("修改了已有圆角源线。");
     }
    });
   }
   foreach(double height in new double[]{4,8})FourPresetCase(log,ref passed,ref failed,"默认/新规格隔离4x"+height,()=>{
    using(var input=new Rectangle3d(Plane.WorldXY,4*s,height*s).ToNurbsCurve()) {
     using(var normal=ProcessWithPreset(doc,input,s,false))AssertPresetDimensions(normal.Curve,Plane.WorldXY,4*s,height*s,1.3*s,s,tol);
     using(var custom=ProcessWithPreset(doc,input,s,true))AssertPresetDimensions(custom.Curve,Plane.WorldXY,4*s,height*s,.8*s,s,tol);
     using(var normal=ProcessWithPreset(doc,input,s,false))AssertPresetDimensions(normal.Curve,Plane.WorldXY,4*s,height*s,1.3*s,s,tol);
    }
   });
   foreach(double width in new double[]{2,2.5,3,4})foreach(int type in new int[]{0,1,2,3,4,5,6}) {
    if(type==0 && width==4)continue;string name="R0.8不改变其他规则/宽"+width+"/类型"+type;
    FourPresetCase(log,ref passed,ref failed,name,()=>{
     Curve input=type==0?new Rectangle3d(Plane.WorldXY,width*s,10*s).ToNurbsCurve():type==1?TestBoard(width,s,false,false):type==2?TestCross(width,s):type==3?CurvedMouthExample(width,s,false):type==4?TestBend(width,s):type==5?TestBranch(width,s,true,false):TestBranch(width,s,false,false);
     using(input)AssertSamePresetOutcome(doc,input,s);
    });
   }
   foreach(double diameter in new double[]{1.55,2,2.55,3,4})FourPresetCase(log,ref passed,ref failed,"R0.8不改变圆孔/直径"+diameter,()=>{using(var input=new Circle(Plane.WorldXY,diameter*s/2).ToNurbsCurve())AssertSamePresetOutcome(doc,input,s);});
   foreach(int counter in new int[]{0,1,2,3,4,5})FourPresetCase(log,ref passed,ref failed,"R0.8反例保留/类型"+counter,()=>{
    Curve input;
    if(counter==0)input=new Ellipse(Plane.WorldXY,2*s,5*s).ToNurbsCurve();
    else if(counter==1)input=Slot(doc,Plane.WorldXY,4*s,10*s,2*s,false);
    else if(counter==2 || counter==3)input=new Rectangle3d(Plane.WorldXY,(counter==2?3.9:4.1)*s,10*s).ToNurbsCurve();
    else if(counter==4)input=new PolylineCurve(new Point3d[]{Point3d.Origin,new Point3d(4*s,0,0),new Point3d(4.2*s,10*s,0),new Point3d(0,10*s,0),Point3d.Origin});
    else input=TestBend(4,s);
    using(input)AssertSamePresetOutcome(doc,input,s);
   });
  }
 }
}
