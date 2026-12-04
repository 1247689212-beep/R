using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  sealed class CornerEdit : IDisposable {
   public double Before,After;public ArcCurve Arc;
   public void Dispose(){if(Arc!=null)Arc.Dispose();}
  }
  static FPoint To2(Plane p,Point3d point) {var v=point-p.Origin;return new FPoint(v*p.XAxis,v*p.YAxis);}
  static FPoint To2(Plane p,Vector3d v){return new FPoint(v*p.XAxis,v*p.YAxis);}
  static Curve SideChain(List<Curve> parts,int a,int b,double tol) {
   var indexes=new List<int>();for(int i=(a+1)%parts.Count;i!=b;i=(i+1)%parts.Count)indexes.Add(i);
   if(indexes.Count==0)return null;
   for(int k=0;k<indexes.Count;k++) {
    var c=parts[indexes[k]];double t;
    if(c.GetNextDiscontinuity(Continuity.G1_continuous,c.Domain.T0,c.Domain.T1,out t))return null;
    if(k>0 && !TangentMatch(parts[indexes[k-1]].TangentAtEnd,c.TangentAtStart))return null;
   }
   if(indexes.Count==1)return parts[indexes[0]].DuplicateCurve();
   var chain=new PolyCurve();foreach(var i in indexes)if(!chain.Append(parts[i])){chain.Dispose();return null;}
   return chain;
  }
  static CornerEdit SolveEnd(Curve before,Curve after,Plane plane,double radius,double tol) {
   bool lineBefore=before.IsLinear(tol),lineAfter=after.IsLinear(tol);
   if(lineBefore==lineAfter)throw new InvalidOperationException("弯曲端角需由直线封口与平滑侧边相接。");
   Curve side=lineBefore?after:before,cap=lineBefore?before:after;
   Point3d corner=lineBefore?after.PointAtStart:before.PointAtEnd;
   Point3d other=lineBefore?before.PointAtStart:after.PointAtEnd;
   bool forward=lineBefore;
   Func<double,double> parameter=f=>forward?side.Domain.T0+f*side.Domain.Length:side.Domain.T1-f*side.Domain.Length;
   Func<double,FPoint> point=f=>{Pulse();return To2(plane,side.PointAt(parameter(f)));};
   Func<double,FPoint> tangent=f=>To2(plane,side.TangentAt(parameter(f))*(forward?1:-1));
   CornerSolution solution;
   try{solution=CornerMath.Solve(point,tangent,To2(plane,corner),To2(plane,other),radius,tol);}
   catch(OperationCanceledException){throw;}
   catch(Exception e){throw new GeometryIssue(e.Message,corner);}
   Point3d onSide=side.PointAt(parameter(solution.CurveFraction));
   Point3d onCap=plane.PointAt(solution.CapPoint.X,solution.CapPoint.Y);
   Point3d center=plane.PointAt(solution.Center.X,solution.Center.Y);double capT;
   if(!cap.ClosestPoint(onCap,out capT) || cap.PointAt(capT).DistanceTo(onCap)>tol)
    throw new GeometryIssue("圆角切点未落在封口直线上。",corner);
   Point3d first=lineBefore?onCap:onSide,last=lineBefore?onSide:onCap;
   var bisector=(first-center)+(last-center);if(!bisector.Unitize())throw new GeometryIssue("端部圆角方向不明确。",corner);
   var arc=new Arc(first,center+bisector*radius,last);var curve=new ArcCurve(arc);
   if(Math.Abs(arc.Radius-radius)>tol || !TangentMatch(before.TangentAt(lineBefore?capT:parameter(solution.CurveFraction)),curve.TangentAtStart)
     || !TangentMatch(curve.TangentAtEnd,after.TangentAt(lineBefore?parameter(solution.CurveFraction):capT))) {
    curve.Dispose();throw new GeometryIssue("R0.9切点未通过半径或相切验证。",corner);
   }
   return new CornerEdit{Before=lineBefore?capT:parameter(solution.CurveFraction),After=lineBefore?parameter(solution.CurveFraction):capT,Arc=curve};
  }
  static EngineResult ProcessBend10(RhinoDoc doc,Curve curve,List<Curve> parts,double scale) {
   double tol=doc.ModelAbsoluteTolerance;Plane plane;curve.TryGetPlane(out plane,tol);
   bool curved=false;int existing=0;
   foreach(var part in parts){if(!part.IsLinear(tol))curved=true;Arc arc;if(part.TryGetArc(out arc,tol) && arc.Radius<=1.31*scale)existing++;}
   for(int i=0;i<parts.Count;i++) {
    var a=parts[(i+parts.Count-1)%parts.Count];var b=parts[i];var c=parts[(i+1)%parts.Count];
    if(a.IsLinear(tol) && b.IsLinear(tol) && c.IsLinear(tol) && Math.Abs(b.GetLength()-Math.Sqrt(0.58)*scale)<=tol
      && Math.Abs(a.TangentAtEnd*c.TangentAtStart)<1e-7)existing++;
   }
   if(!curved)return new EngineResult{Note="跳过：没有匹配的未加工卡口结构。"};
   if(SmoothLoop(parts,tol))return new EngineResult{Completed=true,Note="跳过：轮廓已相切连续，无待倒端角。"};
   var caps=new List<int>();var roundedCaps=new HashSet<int>();
   for(int i=0;i<parts.Count;i++)if(parts[i].IsLinear(tol)) {
    if(FilletArc(parts[(i+parts.Count-1)%parts.Count],scale,tol) && FilletArc(parts[(i+1)%parts.Count],scale,tol)
      && EndWidth(parts[i].GetLength()+1.8*scale,scale)>=0){caps.Add(i);roundedCaps.Add(i);}
    else if(EndWidth(parts[i].GetLength(),scale)>=0)caps.Add(i);
   }
   if(caps.Count!=2) {
    if(existing>0)return new EngineResult{Completed=true,Note="跳过：保留既有加工段，未发现支持的完整未加工结构。"};
    int straight=0;var lengths=new List<string>();
    foreach(var part in parts)if(part.IsLinear(tol)){straight++;lengths.Add((part.GetLength()/scale).ToString("F4",System.Globalization.CultureInfo.InvariantCulture));}
    if(parts.Count==4 && straight==2)throw new GeometryIssue("疑似弯曲卡口，但两个直线端盖长度为["+string.Join(", ",lengths)+"]mm；未匹配同规格2/2.5/3mm。",curve.PointAtStart);
    return new EngineResult{Note="跳过：未发现可加工的直槽、凸台、交叉槽或标准弯曲卡口，不将普通外框标为倒角失败。"};
   }
   int m=EndWidth(parts[caps[0]].GetLength()+(roundedCaps.Contains(caps[0])?1.8*scale:0),scale);
   using(var sideA=SideChain(parts,caps[0],caps[1],tol))
   using(var sideB=SideChain(parts,caps[1],caps[0],tol)) {
    if(sideA==null || sideB==null || sideA.IsLinear(tol) || sideB.IsLinear(tol)) {
     return new EngineResult{Completed=existing>0,Note=existing>0?"跳过：保留既有圆角/切角，其余边界不属于标准弯曲卡口。":"跳过：边界不构成两条平滑弯曲侧边，不强行进入R0.9计算。"};
    }
    if(m!=EndWidth(parts[caps[1]].GetLength()+(roundedCaps.Contains(caps[1])?1.8*scale:0),scale))
     throw new GeometryIssue("弯曲卡口两端宽度不一致。",parts[caps[1]].PointAtStart);
    double width=new double[]{2,2.5,3}[m]*scale;
    if(sideA.GetLength()<2*width || sideB.GetLength()<2*width)throw new GeometryIssue("弯曲侧边太短，端角空间不足。",sideA.PointAtStart);
    // End-cap dimensions identify the stock. Do not reject an otherwise
    // valid spline solely for small width variation far from the edited ends.
    double min=double.MaxValue,max=0;
    for(int swap=0;swap<2;swap++)for(int k=1;k<20;k++) {
     Curve a=swap==0?sideA:sideB,b=swap==0?sideB:sideA;var p=a.PointAtNormalizedLength(k/20.0);double t;
     if(!b.ClosestPoint(p,out t))throw new InvalidOperationException("弯曲宽度测量失败。");
     double distance=p.DistanceTo(b.PointAt(t));min=Math.Min(min,distance);max=Math.Max(max,distance);
    }
    if(min<0.65*width || max>1.5*width)throw new GeometryIssue("侧边间距变化过大，不按等宽弯曲卡口自动加工。",sideA.PointAtStart);
    var ordered=new Curve[]{parts[caps[0]],sideA,parts[caps[1]],sideB};
    var edits=new CornerEdit[4];var result=new PolyCurve();bool accepted=false;
    try {
     for(int i=0;i<4;i++) {
      int cap=i==0 || i==3?caps[0]:caps[1];
      if(roundedCaps.Contains(cap))edits[i]=new CornerEdit{Before=ordered[i].Domain.T1,After=ordered[(i+1)%4].Domain.T0};
      else edits[i]=SolveEnd(ordered[i],ordered[(i+1)%4],plane,0.9*scale,tol);
     }
     for(int i=0;i<4;i++) {
      double start=edits[(i+3)%4].After,end=edits[i].Before;
      if(start>=end)throw new GeometryIssue("两端圆角切点相撞，空间不足。",ordered[i].PointAtStart);
      using(var trimmed=ordered[i].Trim(start,end)) {
       if(trimmed==null || trimmed.GetLength()<=tol)throw new GeometryIssue("圆角修剪后边长不足。",ordered[i].PointAtStart);
       if(!result.Append(trimmed) || (edits[i].Arc!=null && !result.Append(edits[i].Arc)))throw new InvalidOperationException("逐端圆角连接失败。");
      }
     }
     ValidateOutput(result,scale,tol);
     var outputParts=new List<Curve>();
     try {
      ProfileParts(result,outputParts);
      if(!SmoothLoop(outputParts,tol))throw new InvalidOperationException("端部结果不相切。");
      int arcs=0;foreach(var part in outputParts)if(FilletArc(part,scale,tol))arcs++;
      if(arcs!=4)throw new InvalidOperationException("结果不是四个R0.9圆弧。");
     }finally{foreach(var part in outputParts)part.Dispose();}
     accepted=true;
     return new EngineResult{Curve=result,Note=string.Format("完成：{0}mm弯曲卡口，逐端R0.9（保留{3}个已加工端）；侧边抽样间距{1:F3}～{2:F3}mm，原侧边只修剪端部。",width/scale,min/scale,max/scale,roundedCaps.Count)};
    }finally{foreach(var edit in edits)if(edit!=null)edit.Dispose();if(!accepted)result.Dispose();}
   }
  }
 }
}
