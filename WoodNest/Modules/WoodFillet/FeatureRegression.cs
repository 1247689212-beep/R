using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static PolyCurve CurvedMouthExample(double width,double s,bool steep) {
   var result=new PolyCurve();double w=width;double rise=steep?1:.25;
   Action<double,double,double,double> line=(x,y,a,b)=>{using(var c=new LineCurve(new Point3d(x*s,y*s,0),new Point3d(a*s,b*s,0)))result.Append(c);};
   line(-4,-7,w+4,-7);line(w+4,-7,w+4,-2);
   using(var curve=NurbsCurve.Create(false,3,new Point3d[]{new Point3d((w+4)*s,-2*s,0),new Point3d((w+3)*s,-1.5*s,0),new Point3d((w+1)*s,-rise*s,0),new Point3d(w*s,0,0)}))result.Append(curve);
   line(w,0,w,-5);line(w,-5,0,-5);line(0,-5,0,0);
   using(var curve=NurbsCurve.Create(false,3,new Point3d[]{Point3d.Origin,new Point3d(-s,-rise*s,0),new Point3d(-3*s,-1.5*s,0),new Point3d(-4*s,-2*s,0)}))result.Append(curve);
   line(-4,-2,-4,-7);return result;
  }
  static Curve ShallowRecess(double width,double depth,double s) {
   var p=new List<Point3d>();foreach(var xy in new double[][]{new double[]{0,0},new double[]{20,0},new double[]{20,8},new double[]{20-depth,8},new double[]{20-depth,8+width},new double[]{20,8+width},new double[]{20,20},new double[]{0,20},new double[]{0,0}})p.Add(new Point3d(xy[0]*s,xy[1]*s,0));return new PolylineCurve(p);
  }
  static Curve OffsetCrossExample(RhinoDoc doc,double depth,double offset,double s,bool partial) {
   var p=new List<Point3d>();foreach(var xy in new double[][]{
    new double[]{0,-depth},new double[]{4,-depth},new double[]{4,0},new double[]{4+depth+offset,0},new double[]{4+depth+offset,3},new double[]{4,3},
    new double[]{4,3+depth},new double[]{0,3+depth},new double[]{0,3},new double[]{-depth+offset,3},new double[]{-depth+offset,0},new double[]{0,0},new double[]{0,-depth}})p.Add(new Point3d(xy[0]*s,xy[1]*s,0));
   var raw=new PolylineCurve(p);if(!partial)return raw;
   var parts=new List<Curve>();
   try {
    ProfileParts(raw,parts);double r=(depth==2?.5:depth==3?.7:1)*s;var edits=new double[12];foreach(int i in new int[]{0,1,6,7})edits[i]=r;
    using(var result=BuildBranchCorners(doc,parts,edits,r,s,"partial fixture"))return result.Curve.DuplicateCurve();
   }finally{raw.Dispose();foreach(var c in parts)c.Dispose();}
  }
  static void FeatureRegression(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double width in new double[]{2,2.5,3,4})foreach(double angle in new double[]{0,45,90})foreach(bool reverse in new bool[]{false,true})foreach(bool wholeNurbs in new bool[]{false,true}) {
    string name="曲肩U槽"+width+"/"+angle+"/反向"+reverse+"/整条NURBS"+wholeNurbs;Curve input=CurvedMouthExample(width,s,false);
    try {
     if(wholeNurbs){var nc=input.ToNurbsCurve();input.Dispose();input=nc;input.ChangeClosedCurveSeam(input.Domain.ParameterAt(.12));}
     input.Rotate(angle*Math.PI/180,Vector3d.ZAxis,Point3d.Origin);if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("曲肩卡口漏识别："+result.Note);
      ValidateOutput(result.Curve,s,tol);var parts=new List<Curve>();
      try {
       ProfileParts(result.Curve,parts);int arcs=0;bool cap=false;double target=(width>=3?width-.2:width)*s;
       foreach(var part in parts){Arc arc;if(part.TryGetArc(out arc,tol) && Math.Abs(arc.Radius-.5*s)<tol)arcs++;if(part.IsLinear(tol) && Math.Abs(part.GetLength()-target)<tol)cap=true;}
       if(arcs!=2 || !cap)throw new Exception("曲肩定位弧/槽宽错误。");
      }finally{foreach(var p in parts)p.Dispose();}
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("曲肩卡口重复加工。");
     }
     passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}finally{input.Dispose();}
   }
   foreach(double width in new double[]{2,2.5,3,4})foreach(double angle in new double[]{0,37,90})foreach(bool reverse in new bool[]{false,true}) {
    string name="浅U槽"+width+"/"+angle+"/反向"+reverse;
    using(var input=ShallowRecess(width,2,s))try {
     input.Rotate(angle*Math.PI/180,Vector3d.ZAxis,Point3d.Origin);if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("浅槽被跳过。");ValidateOutput(result.Curve,s,tol);
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("浅槽重复加工。");
     }passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(double depth in new double[]{2,3,4})foreach(double angle in new double[]{0,90})foreach(bool reverse in new bool[]{false,true})foreach(bool partial in new bool[]{false,true}) {
    string name="偏心非等宽十字"+depth+"/"+angle+"/反向"+reverse+"/部分完成"+partial;
    using(var input=OffsetCrossExample(doc,depth,.13356,s,partial))try {
     input.Rotate(angle*Math.PI/180,Vector3d.ZAxis,Point3d.Origin);if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("偏心十字漏识别。");var parts=new List<Curve>();
      try {
       ProfileParts(result.Curve,parts);int count=0;double r=(depth==2?.5:depth==3?.7:1)*s;
       foreach(var part in parts){Arc arc;if(part.TryGetArc(out arc,tol)){if(Math.Abs(arc.Radius-r)>tol)throw new Exception("偏心凸台半径错误。");count++;}}
       if(count!=8)throw new Exception("偏心十字没有完成8个外角。");
      }finally{foreach(var part in parts)part.Dispose();}
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("偏心凸台重复加工。");
     }passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(double width in new double[]{2,2.5,3,4}) {
    string name="超严格角阈值的近矩形"+width;
    using(var input=new PolylineCurve(new Point3d[]{new Point3d(0,0,0),new Point3d(width*s,1e-7*s,0),new Point3d((width-1e-6)*s,8*s,0),new Point3d(-2e-6*s,8*s,0),Point3d.Origin}))try {
     using(var result=ProcessGeometry(doc,input,s))if(result.Curve==null)throw new Exception("公差内矩形仍漏识别。");passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(bool steep in new bool[]{false,true}) {
    try {
     if(steep)using(var input=CurvedMouthExample(3,s,true)) {
      var parts=new List<Curve>();try{ProfileParts(input,parts);using(var result=PlanCurvedSlots(doc,input,parts,s))if(result!=null)throw new Exception("陡曲肩被自动当标准U槽。");}finally{foreach(var p in parts)p.Dispose();}
     }else using(var input=ShallowRecess(3,1.3,s)) {
      bool rejected=false;try{using(var result=ProcessGeometry(doc,input,s)){} }catch(GeometryIssue){rejected=true;}
      if(!rejected)throw new Exception("真实空间不足没有拒绝。");
     }
     passed++;log.AppendLine("PASS 反例："+(steep?"陡曲肩不按新增规则处理":"真实过浅槽仍拒绝"));
    }catch(Exception e){failed++;log.AppendLine("FAIL 新特征反例："+e.Message);}
   }
   foreach(int invalid in new int[]{0,1,2}) {
    Curve input=invalid==0?(Curve)CurvedMouthExample(3.2,s,false):invalid==1?OffsetCrossExample(doc,2,.4,s,true):
     new PolylineCurve(new Point3d[]{Point3d.Origin,new Point3d(3*s,0,0),new Point3d(3.2*s,8*s,0),new Point3d(0,8*s,0),Point3d.Origin});
    using(input)try {
     using(var result=ProcessGeometry(doc,input,s))if(result.Curve!=null)throw new Exception("不符合规格/偏心边界/矩形公差的轮廓被强行加工。");
     passed++;log.AppendLine("PASS 排除反例"+invalid+"：非规格曲肩/过偏十字/梯形");
    }catch(Exception e){failed++;log.AppendLine("FAIL 排除反例"+invalid+"："+e.Message);}
   }
  }
 }
}
