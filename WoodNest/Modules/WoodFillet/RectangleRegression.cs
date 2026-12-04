using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static void RectangleRegression(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double width in new double[]{2,2.5,3,4})foreach(double noise in new double[]{-0.000000055,0,0.0004})
   foreach(bool square in new bool[]{false,true})foreach(bool reverse in new bool[]{false,true})foreach(int format in new int[]{0,1,2}) {
    string name="矩形退化边界 "+width+"/误差"+noise+"/方孔"+square+"/反向"+reverse+"/格式"+format;
    Curve input=null;
    try {
     double w=(width+noise)*s,h=(square?width+noise+3e-13:10)*s;
     var plane=new Plane(new Point3d(1128*s,113*s,1.40290835*s),new Vector3d(.0001,.0002,1));
     plane.Rotate((format==0?0:format==1?45:87.3)*Math.PI/180,plane.Normal);
     var p=new Point3d[]{plane.PointAt(0,0),plane.PointAt(w,0),plane.PointAt(w,h),plane.PointAt(0,h),plane.PointAt(0,0)};
     // Reproduce the tiny out-of-plane and squareness errors of Make2D.
     p[1]+=plane.Normal*5e-9*s;p[2]+=plane.XAxis*3e-8*s;
     if(format==0)input=new PolylineCurve(p);
     else if(format==1)using(var poly=new PolylineCurve(p)){input=poly.ToNurbsCurve();input.ChangeClosedCurveSeam(input.Domain.ParameterAt(.125));}
     else {
      var poly=new PolyCurve();
      for(int i=0;i<4;i++) {
       var mid=p[i]+(p[i+1]-p[i])*.53;
       using(var a=new LineCurve(p[i],mid))using(var b=new LineCurve(mid,p[i+1]).ToNurbsCurve()){poly.Append(a);poly.Append(b);}
      }input=poly;
     }
     if(reverse)input.Reverse();
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Curve==null)throw new Exception("应加工但跳过："+result.Note);
      ValidateOutput(result.Curve,s,tol);
      var pieces=new List<Curve>();
      try {
       ProfileParts(result.Curve,pieces);double radius=(width==2?(square?.85:1):width==2.5?.5:1.3)*s;
       int arcs=0;
       foreach(var piece in pieces) {
        Arc arc;if(piece.TryGetArc(out arc,tol)){arcs++;if(Math.Abs(arc.Radius-radius)>tol)throw new Exception("目标半径改变。");}
        if(piece.GetLength()<=tol)throw new Exception("结果出现公差以下残边。");
       }
       if(width==2 && square && arcs!=4)throw new Exception("2mm方孔应保留四段独立圆角。");
      }finally{foreach(var piece in pieces)piece.Dispose();}
      using(var local=result.Curve.DuplicateCurve()) {
       local.Transform(Transform.PlaneToPlane(plane,Plane.WorldXY));var box=local.GetBoundingBox(true);
       if(Math.Abs((box.Max.X-box.Min.X)-w)>tol || Math.Abs((box.Max.Y-box.Min.Y)-h)>tol)
        throw new Exception("外形尺寸偏差超过公差。");
       if(box.Center.DistanceTo(new Point3d(w/2,h/2,0))>tol)throw new Exception("中心偏移超过公差。");
      }
      using(var repeat=ProcessGeometry(doc,result.Curve,s))if(repeat.Curve!=null)throw new Exception("重复加工。");
     }
     passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
    finally{if(input!=null)input.Dispose();}
   }
   foreach(bool bowtie in new bool[]{false,true}) {
    try {
     Curve input=bowtie?new PolylineCurve(new Point3d[]{new Point3d(0,0,0),new Point3d(3*s,3*s,0),new Point3d(0,3*s,0),new Point3d(3*s,0,0),Point3d.Origin})
      :(Curve)new Rectangle3d(Plane.WorldXY,1.95*s,10*s).ToNurbsCurve();
     using(input) {
      if(bowtie) {
       bool rejected=false;
       try{using(var result=ProcessGeometry(doc,input,s)){} }catch(GeometryIssue){rejected=true;}
       if(!rejected)throw new Exception("自交轮廓未拒绝。");
      }else using(var result=ProcessGeometry(doc,input,s)) {
       if(result.Curve==null)throw new Exception("1.95mm槽漏加工。");
       int count=0;var pieces=new List<Curve>();
       try {
        ProfileParts(result.Curve,pieces);
        foreach(var piece in pieces){Arc arc;if(piece.TryGetArc(out arc,tol)){
         if(Math.Abs(arc.Radius-.78*s)>tol)throw new Exception("短边半径并非R0.78。");count++;
        }}
        var box=result.Curve.GetBoundingBox(true);
        if(count!=4 || Math.Abs(box.Diagonal.X-1.95*s)>tol || Math.Abs(box.Diagonal.Y-10*s)>tol)
         throw new Exception("短边圆角数量或原尺寸改变。");
       }finally{foreach(var piece in pieces)piece.Dispose();}
      }
     }
     passed++;log.AppendLine("PASS "+(bowtie?"保持拒绝真实自交":"1.95mm短边四角R0.78，原尺寸保留"));
    }catch(Exception e){failed++;log.AppendLine("FAIL 反例："+e.Message);}
   }
  }
 }
}
