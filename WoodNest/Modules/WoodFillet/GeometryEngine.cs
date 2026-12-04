using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodFilletR13 {
 internal sealed class GeometryIssue : Exception {
  public Point3d Location;
  public GeometryIssue(string message,Point3d location):base(message){Location=location;}
 }
 public sealed partial class WoodFilletCommand {
  internal sealed class EditPlan {
   public double Before,After,Radius,BumpDepth;public bool Relief;public Vector3d Bump;
  }
  internal sealed class EngineResult : IDisposable {
   public Curve Curve;public string Note;public bool Completed;public string Kind;
   public string Decisions,RemainingRoles;
   public List<FeatureReview> Reviews=new List<FeatureReview>();
   public void Dispose(){if(Curve!=null)Curve.Dispose();}
  }
  static void CheckSimple(Curve c,double tol) {
   WoodNest.MachiningCurves.RequireUiThread();
   if(!WoodNest.MachiningCurves.IsGeometrySafe(c,tol) || !c.IsClosed)throw new InvalidOperationException("倒圆轮廓无效、退化或坐标非有限值。");
   Plane plane;if(!c.TryGetPlane(out plane,tol))throw new InvalidOperationException("轮廓不共面。");
   using(var hits=Intersection.CurveSelf(c,tol)) {
    if(hits!=null && hits.Count>0)throw new GeometryIssue("轮廓自交或重叠。",hits[0].PointA);
   }
   if(!WoodNest.MachiningCurves.IsGeometrySafe(c,tol,true))throw new GeometryIssue("轮廓面积无效或退化。",c.PointAtStart);
  }
  static void MergeStraight(List<Curve> parts,double tol) {
   bool changed=true;
   while(changed && parts.Count>1) {
    changed=false;
    for(int i=0;i<parts.Count;i++) {
     int j=(i+1)%parts.Count;var a=parts[i];var b=parts[j];
     if(a.IsLinear(tol) && b.IsLinear(tol) && a.PointAtEnd.DistanceTo(b.PointAtStart)<=tol
      && a.TangentAtEnd*b.TangentAtStart>1-1e-10) {
      var merged=new LineCurve(a.PointAtStart,b.PointAtEnd);
      a.Dispose();b.Dispose();
      if(j==0){parts.RemoveAt(i);parts[0]=merged;}else{parts[i]=merged;parts.RemoveAt(j);}
      changed=true;break;
     }
    }
   }
  }
  static void ValidateOutput(Curve curve,double scale,double tol) {
   CheckSimple(curve,tol);
   var parts=new List<Curve>();
   try {
    ProfileParts(curve,parts);
    foreach(var p in parts)if(p.GetLength()<=tol)throw new GeometryIssue("结果含公差以下的极短线段。",p.PointAtStart);
    for(int i=0;i<parts.Count;i++)if(parts[i].PointAtEnd.DistanceTo(parts[(i+1)%parts.Count].PointAtStart)>tol)
     throw new GeometryIssue("结果存在断口。",parts[i].PointAtEnd);
   }finally{foreach(var p in parts)p.Dispose();}
  }
  static bool ExistingOtherTip(List<Curve> parts,double[] turns,int tip,bool fromPrev,int kind,double scale,double tol) {
   int n=parts.Count,front=fromPrev?tip:(tip+n-1)%n,connector=fromPrev?(tip+1)%n:(tip+n-2)%n;
   int side=fromPrev?(tip+2)%n:(tip+n-3)%n;
   if(turns[fromPrev?(side+1)%n:side]>-0.999999)return false;
   var f=parts[front];var c=parts[connector];var s=parts[side];
   if(!f.IsLinear(tol) || !s.IsLinear(tol))return false;
   var tf=f.PointAtEnd-f.PointAtStart;var ts=s.PointAtEnd-s.PointAtStart;tf.Unitize();ts.Unitize();
   if(Math.Abs(tf*ts)>1e-7)return false;
   double fa,sa;
   if(!Intersection.LineLine(new Line(f.PointAtStart,f.PointAtEnd),new Line(s.PointAtStart,s.PointAtEnd),out fa,out sa))return false;
   var corner=new Line(f.PointAtStart,f.PointAtEnd).PointAt(fa);
   double onFront=corner.DistanceTo(fromPrev?f.PointAtEnd:f.PointAtStart);
   double onSide=corner.DistanceTo(fromPrev?s.PointAtStart:s.PointAtEnd);
   if(Match(s.GetLength()+onSide,scale)!=kind)return false;
   if(kind==1) {
    if(!c.IsLinear(tol))return false;
    // On an already-cut face the other end might also be shortened.
    // Accept either documented cut pair as evidence for the original root.
    return (Math.Abs(onFront-0.3*scale)<=tol && Math.Abs(onSide-0.7*scale)<=tol) ||
     (Math.Abs(onFront-0.7*scale)<=tol && Math.Abs(onSide-0.3*scale)<=tol);
   }
   Arc arc;double radius=(kind==0?0.5:kind==2?0.7:1)*scale;
   return c.TryGetArc(out arc,tol) && Math.Abs(arc.Radius-radius)<=tol && Math.Abs(onFront-radius)<=tol && Math.Abs(onSide-radius)<=tol;
  }
  static bool IsTwinTabGap(int i,List<Curve> parts,bool[] line,double[] len,Vector3d[] direction,double[] turns,double scale,double tol) {
   int n=line.Length,leftOuter=(i+n-1)%n,leftRoot=(i+n-2)%n,rightInner=(i+3)%n,rightOuter=(i+4)%n,rightRoot=(i+5)%n;
   int kind=Match(len[i],scale);if(kind<0 || Match(len[(i+2)%n],scale)!=kind)return false;
   // Two complete positive tabs return to the same root line. A single
   // recess, or a fork with unequal outer/inner walls, must not match.
   bool first=line[leftRoot] && line[leftOuter] && turns[leftRoot]<=-.999999 && turns[leftOuter]>=.999999
    && Math.Abs(len[leftRoot]-len[i])<=tol && direction[leftRoot]*direction[i]<=-.999999
    && Math.Abs(direction[leftRoot]*direction[leftOuter])<=1e-7;
   bool second=line[rightInner] && line[rightOuter] && turns[rightOuter]>=.999999 && turns[rightRoot]<=-.999999
    && Math.Abs(len[rightOuter]-len[(i+2)%n])<=tol && direction[rightOuter]*direction[(i+2)%n]<=-.999999
    && Math.Abs(direction[rightInner]*direction[rightOuter])<=1e-7;
   if(!first)first=ExistingOtherTip(parts,turns,i,false,kind,scale,tol);
   if(!second)second=ExistingOtherTip(parts,turns,rightInner,true,kind,scale,tol);
   return first && second;
  }
  static EngineResult ProcessGeometry(RhinoDoc doc,Curve curve,double scale) {
   return ProcessGeometryCore(doc,curve,scale,64,null,ProcessingSettings.Automatic);
  }
  static EngineResult ProcessGeometryCore(RhinoDoc doc,Curve curve,double scale,int remaining,List<LocalRole> roles,ProcessingSettings settings) {
   if(remaining<=0)throw new GeometryIssue("同一轮廓局部处理超过64步，已保留源线。",curve.PointAtStart);
   double tol=doc.ModelAbsoluteTolerance;CheckSimple(curve,tol);
   var hole=PlanScrewHole(doc,curve,scale);if(hole!=null)return hole;
   var parts=new List<Curve>();
   try {
    ProfileParts(curve,parts);MergeStraight(parts,tol);
    var preset=PlanRoundedFourPreset(doc,curve,parts,scale,settings);if(preset!=null)return preset;
    var curved=PlanCurvedSlots(doc,curve,parts,scale,settings.SlotOffsetMm);
    if(curved!=null) {
     try {
      if(roles!=null && roles.Count>0) {
       try{var afterCurved=CollectCandidates(doc,curved.Curve,scale);DecideCandidates(afterCurved,roles,tol);}
       catch(InvalidOperationException e){curved.Dispose();return ReviewOnly(curve,"曲肩加工可能影响已标记局部，保留原轮廓："+e.Message);}
      }
      var rest=ProcessGeometryCore(doc,curved.Curve,scale,remaining-1,roles,settings);
      if(rest.Curve==null){curved.Decisions=rest.Decisions;curved.RemainingRoles=rest.RemainingRoles;curved.Reviews.AddRange(rest.Reviews);rest.Dispose();return curved;}
      rest.Note=curved.Note+"；"+rest.Note;curved.Dispose();return rest;
     }catch{curved.Dispose();throw;}
    }
    var branch=PlanBranchSlots(doc,curve,parts,scale);
    if(branch!=null)return branch;
    var result=PlanFeatures(doc,curve,parts,scale,roles,settings);
    if(result!=null)return result;
    // Completed round/chamfer portions are kept as exact source segments;
    // unsupported curved outlines do not get sent to a polygon rebuilder.
    return ProcessBend10(doc,curve,parts,scale);
   }finally{foreach(var p in parts)p.Dispose();}
  }
  static EngineResult PlanFeatures(RhinoDoc doc,Curve original,List<Curve> parts,double s,List<LocalRole> roles,ProcessingSettings settings) {
   double tol=doc.ModelAbsoluteTolerance;int n=parts.Count;
   if(n<4)return null;
   Plane plane;if(!original.TryGetPlane(out plane,tol))return null;
   var pts=new Point3d[n];var line=new bool[n];var len=new double[n];var u=new Vector3d[n];var turns=new double[n];
   double area=0;Point3d last=parts[n-1].PointAtEnd;
   foreach(var c in parts)for(int j=0;j<16;j++) {
    var p=c.PointAtNormalizedLength(j/16.0);
    area+=Vector3d.CrossProduct(last-plane.Origin,p-plane.Origin)*plane.Normal;last=p;
   }
   area+=Vector3d.CrossProduct(last-plane.Origin,parts[0].PointAtStart-plane.Origin)*plane.Normal;
   if(Math.Abs(area)<tol*tol)return null;
   for(int i=0;i<n;i++) {
    Pulse();
    pts[i]=parts[i].PointAtStart;line[i]=parts[i].IsLinear(tol);len[i]=parts[i].GetLength();
    u[i]=parts[i].PointAtEnd-pts[i];u[i].Unitize();
    turns[i]=Vector3d.CrossProduct(parts[(i+n-1)%n].TangentAtEnd,parts[i].TangentAtStart)*plane.Normal*Math.Sign(area);
   }
   if(n==4 && line[0] && line[1] && line[2] && line[3]) {
    for(int i=0;i<4;i++)if(Math.Abs(u[i]*u[(i+1)%4])>Math.Max(1e-7,tol/Math.Max(len[i],len[(i+1)%4])))return null;
    int edge=len[0]<=len[1]?0:1,m=Match(len[edge],s);
    double width=(len[edge]+len[(edge+2)%4])/2,height=(len[(edge+1)%4]+len[(edge+3)%4])/2;
    bool square=IsTwoMillimeterSquare(width,height,s,tol);
    if(m<0 && !square)return new EngineResult{Note="跳过：普通矩形外框，无卡口规格。"};
    double radius=(square?.85:settings.RadiusMm>0 && m!=1?settings.RadiusMm:m==0?1:m==1?.5:m==3 && settings.FourMmR08?.8:1.3)*s;
    bool adaptive=!square && m!=1 && Math.Min(width,height)<2*radius-tol;
    if(adaptive)radius=.4*Math.Min(width,height);
    var center=Point3d.Origin;foreach(var point in pts)center+=point-Point3d.Origin;center=Point3d.Origin+(center-Point3d.Origin)/4;
    var p=new Plane(center,u[edge],-u[(edge+3)%4]);p.Origin=p.PointAt(-width/2,-height/2);
    double maxCorrection=0;
    for(int j=0;j<4;j++) {
     var expected=p.PointAt(j==1 || j==2?width:0,j>=2?height:0);
     maxCorrection=Math.Max(maxCorrection,expected.DistanceTo(pts[(edge+j)%4]));
    }
    if(maxCorrection>tol)throw new GeometryIssue("矩形四角偏差超过文档公差，未自动改形。",center);
    var output=Slot(doc,p,width,height,radius,m==1);
    if(output==null)throw new GeometryIssue("直卡口圆角生成失败。",pts[edge]);
    try{ValidateOutput(output,s,tol);}catch{output.Dispose();throw;}
    return new EngineResult{Curve=output,Kind="StraightSlot",Note=square?"完成：2×2mm 方卡口四角固定 R0.85。":adaptive?
     string.Format("完成：独立直卡口，短边按40%调整至R{0:0.####}mm。",radius/s):
     m==3 && settings.FourMmR08?"完成：4mm独立矩形卡口四角R0.8，尺寸/闭合检查通过。":"完成：独立直卡口，尺寸/闭合检查通过；公差内残余边已归并。"};
   }
   var plans=new EditPlan[n];for(int i=0;i<n;i++)plans[i]=new EditPlan();
   var occupied=new bool[n];var blocked=new bool[n];var shifts=new Vector3d[n];int slots=0,tips=0;
   var candidates=DetectCandidates(parts,line,len,u,turns,s,tol);
   try{DecideCandidates(candidates,roles,tol);}catch(InvalidOperationException e){return ReviewOnly(original,e.Message);}
   var reviews=new List<FeatureReview>();var remainingRoles=new List<LocalRole>();
   foreach(var candidate in candidates) {
    if(candidate.Choice==FeatureChoice.Review || candidate.Choice==FeatureChoice.Keep) {
     foreach(int vertex in candidate.Claims)blocked[vertex]=true;
     if(candidate.Choice==FeatureChoice.Review)reviews.Add(new FeatureReview{Location=candidate.Location,Reason=candidate.Reason});
     if(candidate.Explicit)remainingRoles.Add(new LocalRole{Choice=candidate.Requested,Anchors=candidate.Anchors});
    }
   }
   foreach(var candidate in candidates) {
    if(candidate.Choice!=FeatureChoice.CrossSlot)continue;
    int i=candidate.Start,j=(i+1)%n,k=(i+2)%n,l=(i+3)%n,m=candidate.Kind;
    if(m<0){candidate.Choice=FeatureChoice.Review;candidate.Reason="局部槽宽不在交叉槽规格内，未缩宽。";foreach(int vertex in candidate.Claims)blocked[vertex]=true;reviews.Add(new FeatureReview{Location=candidate.Location,Reason=candidate.Reason});if(candidate.Explicit)remainingRoles.Add(new LocalRole{Choice=candidate.Requested,Anchors=candidate.Anchors});continue;}
    double shift=(!settings.Relief && !settings.InnerRound && m>=2&&!candidate.Reduced?0.1*s:0)-settings.SlotOffsetMm*s/2;
    if(len[j]-2*shift<=2*tol)throw new GeometryIssue("补偿后凹槽宽度不足。",candidate.Location);
    shifts[i]+=u[j]*shift;shifts[j]+=u[j]*shift;shifts[k]-=u[j]*shift;shifts[l]-=u[j]*shift;
    if(settings.Relief || settings.InnerRound) {
     foreach(int corner in new[]{j,k}) {
      var plan=plans[corner];plan.Relief=settings.Relief;plan.Radius=(settings.RadiusMm>0?settings.RadiusMm:.5)*s;
      plan.Before=plan.After=plan.Radius;
     }
    }else {
     plans[i].Before=0.3*s;plans[i].After=0.7*s;plans[l].Before=0.7*s;plans[l].After=0.3*s;
     plans[i].Bump=u[j];plans[k].Bump=-u[j];plans[i].BumpDepth=plans[k].BumpDepth=(m==0?0.15:0.25)*s;
    }
    occupied[i]=occupied[j]=occupied[k]=occupied[l]=true;slots++;
   }
   for(int i=0;i<n;i++) {
    int prev=(i+n-1)%n,next=(i+1)%n;
    if(occupied[i] || blocked[i] || !line[prev] || !line[i] || turns[i]<0.999999 || Math.Abs(u[prev]*u[i])>1e-7)continue;
    int a=turns[prev]<-0.999999 && line[(prev+n-1)%n]?Match(len[prev],s):-1;
    int b=turns[next]<-0.999999 && line[next]?Match(len[i],s):-1;
    // A stair tread can border two matched lengths. Neither direction is
    // a full convex tip here, so it must not block other features.
    if(a>=0 && b>=0)continue;
    int m=a>=0?a:b;
    if(m<0)continue;
    bool fromPrev=a>=0;int other=fromPrev?next:prev,shoulder=fromPrev?(i+2)%n:(i+n-2)%n;
    int side=fromPrev?next:shoulder;
    bool wholePair=line[side] && turns[other]>=0.999999 && turns[shoulder]<=-0.999999 && Match(len[side],s)==m
     && Math.Abs(u[(other+n-1)%n]*u[other])<=1e-7;
    if(!wholePair && !ExistingOtherTip(parts,turns,i,fromPrev,m,s,tol))continue;
    if(m==1) {
     if((turns[prev]<0)==(turns[next]<0))throw new GeometryIssue("凸台前端与侧边方向不明确。",pts[i]);
     double frontLength=fromPrev?len[i]:len[prev];
     double sideLength=fromPrev?len[prev]:len[i];
     // If the opposite corner is already cut, recover the uncut end span.
     if(!wholePair) {
      int connector=fromPrev?next:(prev+n-1)%n;
      double angle=Math.Abs(parts[connector].TangentAtStart*(fromPrev?u[i]:u[prev]));
      frontLength+=(angle<0.6?0.3:0.7)*s;
     }
     double frontCut=frontLength>=sideLength-tol?0.3:0.7;
     plans[i].Before=(fromPrev?1-frontCut:frontCut)*s;
     plans[i].After=(fromPrev?frontCut:1-frontCut)*s;
    }else{plans[i].Radius=(settings.RadiusMm>0?settings.RadiusMm:m==0?0.5:m==2?0.7:1)*s;plans[i].Before=plans[i].After=plans[i].Radius;}
    tips++;
   }
   if(slots==0 && tips==0) {
    if(candidates.Count==0)return null;
    var preserved=new EngineResult{Completed=reviews.Count==0,Note=reviews.Count>0?"待确认区域保留原线。":"按局部用途保持当前轮廓。",Decisions=DecisionText(candidates,s),RemainingRoles=SerializeRoles(remainingRoles)};
    preserved.Reviews.AddRange(reviews);return preserved;
   }
   for(int i=0;i<n;i++)pts[i]+=shifts[i];
   var radii=new double[n];
   for(int i=0;i<n;i++)radii[i]=plans[i].Radius;
   for(int i=0;i<n;i++)if(line[i]){
    var edge=pts[(i+1)%n]-pts[i];
    if(edge*u[i]<=tol)throw new GeometryIssue("补偿后边长不足或边界反向。",pts[i]);
    u[i]=edge;len[i]=edge.Length;u[i].Unitize();
   }
   for(int i=0;i<n;i++)if(line[i]) {
    int next=(i+1)%n;
    double reserved=(plans[i].Radius==0?plans[i].After:0)+(plans[next].Radius==0?plans[next].Before:0);
    LimitRadius(radii,i,next,len[i]-reserved,tol);
   }
   int adjusted=0;
   for(int i=0;i<n;i++)if(radii[i]<plans[i].Radius) {
    if(radii[i]<=tol)throw new GeometryIssue("短边小于有效加工公差。",pts[i]);
    plans[i].Radius=plans[i].Before=plans[i].After=radii[i];adjusted++;
   }
   for(int i=0;i<n;i++)if(line[i] && plans[i].After+plans[(i+1)%n].Before>=len[i]-tol)
    throw new GeometryIssue("圆角/切角空间不足，邻角会相撞。",pts[i]);
   var outputCurve=new PolyCurve();int expectedArcs=0;
   try {
    for(int i=0;i<n;i++) {
     int prev=(i+n-1)%n,next=(i+1)%n;var plan=plans[i];
     var start=pts[i]-u[prev]*plan.Before;var end=pts[i]+u[i]*plan.After;
     if(plan.Before>0) {
      if(plan.Radius>0) {
       var center=plan.Relief?pts[i]:pts[i]-u[prev]*plan.Radius+u[i]*plan.Radius;
       var radial=(start-center)+(end-center);radial.Unitize();if(plan.Relief)radial.Reverse();
       var arc=new Arc(start,center+radial*plan.Radius,end);
       if(Math.Abs(arc.Radius-plan.Radius)>tol)throw new GeometryIssue("凸台圆角半径验证失败。",pts[i]);
       using(var c=new ArcCurve(arc))if(!outputCurve.Append(c))throw new InvalidOperationException("圆角连接失败。");expectedArcs++;
      }else using(var cut=new LineCurve(start,end))if(!outputCurve.Append(cut))throw new InvalidOperationException("切角连接失败。");
     }
     if(!line[i]) {
      if(plans[next].Before>0 || plan.After>0 || pts[i].DistanceTo(parts[i].PointAtStart)>tol || pts[next].DistanceTo(parts[i].PointAtEnd)>tol)
       throw new GeometryIssue("局部加工会改变邻接曲线，源轮廓保留。",pts[i]);
      if(!outputCurve.Append(parts[i]))throw new InvalidOperationException("原曲线连接失败。");continue;
     }
     var finish=pts[next]-u[i]*plans[next].Before;
     if(plan.BumpDepth>0) {
      double r=0.5*s,d=plan.BumpDepth,half=Math.Sqrt(r*r-(r-d)*(r-d));
      double availableStart=(end-pts[i])*u[i],availableEnd=(finish-pts[i])*u[i];
      double minCenter=availableStart+half+2*tol,maxCenter=availableEnd-half-2*tol;
      if(minCenter>maxCenter)throw new GeometryIssue("交叉槽太浅，指定内凸弧和入口切角确实无法容纳。",pts[i]);
      double position=len[i]/2;
      if(position<minCenter || position>maxCenter)position=(minCenter+maxCenter)/2;
      var middle=pts[i]+u[i]*position;
      var left=middle-u[i]*half;var right=middle+u[i]*half;
      if((left-end)*u[i]<=tol || (finish-right)*u[i]<=tol)throw new GeometryIssue("交叉槽太浅，内凸弧与入口切角重叠。",middle);
      using(var c=new LineCurve(end,left))outputCurve.Append(c);
      var arc=new Arc(left,middle+plan.Bump*d,right);
      if(Math.Abs(arc.Radius-r)>tol)throw new GeometryIssue("交叉槽内凸弧半径验证失败。",middle);
      using(var c=new ArcCurve(arc))outputCurve.Append(c);
      using(var c=new LineCurve(right,finish))outputCurve.Append(c);expectedArcs++;
     }else using(var c=new LineCurve(end,finish))if(!outputCurve.Append(c))throw new InvalidOperationException("边线连接失败。");
    }
    ValidateOutput(outputCurve,s,tol);
    var accepted=new EngineResult{Curve=outputCurve,Note=string.Format("完成：{0}{1}处、凸台端角{2}个；原有曲线段保留。",settings.Relief?"避空槽":settings.InnerRound?"内圆角槽":"交叉槽",slots,tips)+
     (adjusted==0?"":string.Format(" {0} 个短边端角按边长40%调整。",adjusted)),Decisions=DecisionText(candidates,s),RemainingRoles=SerializeRoles(remainingRoles)};
    accepted.Reviews.AddRange(reviews);return accepted;
   }catch{outputCurve.Dispose();throw;}
  }
  static bool IsTwoMillimeterSquare(double width,double height,double scale,double tol) {
   return Math.Abs(width-height)<=tol && Math.Min(width,height)>=1.95*scale-1e-8*scale &&
    Math.Max(width,height)<=2.05*scale+1e-8*scale;
  }
  static void LimitRadius(double[] radii,int a,int b,double length,double tol) {
   if(Math.Max(radii[a],radii[b])*2<=length+tol)return;
   double limit=Math.Max(0,.4*length);
   radii[a]=Math.Min(radii[a],limit);
   radii[b]=Math.Min(radii[b],limit);
  }
 }
}
