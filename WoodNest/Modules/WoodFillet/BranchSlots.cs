using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  sealed class BranchCorner {
   public Point3d Point;public int RawIndex=-1;public double ExistingRadius;
  }
  // Uniform-width plus/T outlines, including correctly rounded portions.
  // This is deliberately narrower than general protrusion recognition.
  static EngineResult PlanBranchSlots(RhinoDoc doc,Curve original,List<Curve> parts,double scale) {
   double tol=doc.ModelAbsoluteTolerance;int n=parts.Count;if(n<8)return null;
   Plane plane;if(!original.TryGetPlane(out plane,tol))return null;
   var corners=new List<BranchCorner>();
   for(int i=0;i<n;i++) {
    var before=parts[(i+n-1)%n];var part=parts[i];var after=parts[(i+1)%n];
    if(part.IsLinear(tol)) {
     if(before.IsLinear(tol)) {
      double dot=before.TangentAtEnd*part.TangentAtStart;
      if(Math.Abs(dot)>1e-7)return null;
      corners.Add(new BranchCorner{Point=part.PointAtStart,RawIndex=i});
     }
    }else {
     Arc arc;
     if(!part.TryGetArc(out arc,tol) || Math.Abs(arc.Angle-Math.PI/2)>1e-6 || !before.IsLinear(tol) || !after.IsLinear(tol))return null;
     if(!TangentMatch(before.TangentAtEnd,part.TangentAtStart) || !TangentMatch(part.TangentAtEnd,after.TangentAtStart))return null;
     var a=new Line(before.PointAtStart,before.PointAtEnd);var b=new Line(after.PointAtStart,after.PointAtEnd);double ta,tb;
     if(!Intersection.LineLine(a,b,out ta,out tb))return null;
     var corner=a.PointAt(ta);
     if(corner.DistanceTo(b.PointAt(tb))>tol || Math.Abs(corner.DistanceTo(part.PointAtStart)-arc.Radius)>tol
      || Math.Abs(corner.DistanceTo(part.PointAtEnd)-arc.Radius)>tol)return null;
     corners.Add(new BranchCorner{Point=corner,ExistingRadius=arc.Radius});
    }
   }
   int count=corners.Count;if(count!=8 && count!=12)return null;
   var directions=new Vector3d[count];var lengths=new double[count];var turns=new double[count];
   double area=0;
   for(int i=0;i<count;i++) {
    var a=corners[i].Point;var b=corners[(i+1)%count].Point;
    directions[i]=b-a;lengths[i]=directions[i].Length;if(lengths[i]<=tol || !directions[i].Unitize())return null;
    area+=Vector3d.CrossProduct(a-plane.Origin,b-plane.Origin)*plane.Normal;
   }
   if(Math.Abs(area)<tol*tol)return null;
   int convex=0,concave=0;
   for(int i=0;i<count;i++) {
    var a=directions[(i+count-1)%count];var b=directions[i];
    if(Math.Abs(a*b)>1e-7)return null;
    turns[i]=Vector3d.CrossProduct(a,b)*plane.Normal*Math.Sign(area);
    if(turns[i]>0.999999)convex++;else if(turns[i]<-0.999999)concave++;else return null;
    if(turns[i]<0 && corners[i].ExistingRadius>0)return null;
   }
   bool cross=count==12 && convex==8 && concave==4,tshape=count==8 && convex==6 && concave==2;
   if(!cross && !tshape)return null;
   if(cross) {var offset=PlanOffsetCross(doc,parts,corners,directions,lengths,turns,scale);if(offset!=null)return offset;}
   // A T has a fourth convex-to-convex edge: its uninterrupted back.
   // It spans the whole stem and is longer than each of the three end faces.
   int back=-1;
   if(tshape)for(int i=0;i<count;i++)if(turns[i]>0 && turns[(i+1)%count]>0)
    if(back<0 || lengths[i]>lengths[back])back=i;
   int faces=0,kind=-1;
   for(int i=0;i<count;i++)if(turns[i]>0 && turns[(i+1)%count]>0) {
    if(i==back)continue;
    int match=Match(lengths[i],scale);
    // All three/four end faces must identify the SAME width.
    if(match<0 || match==1 || (kind>=0 && match!=kind))return null;
    kind=match;faces++;
   }
   if(faces!=(cross?4:3) || kind<0)return null;
   if(back>=0 && lengths[back]<=new double[]{2,2.5,3,4}[kind]*scale+tol)return null;
   var shortShoulders=new HashSet<int>();
   if(cross && kind==2) {
    var ends=new List<int>();
    for(int i=0;i<count;i++)if(turns[i]>0 && turns[(i+1)%count]>0)ends.Add(i);
    var shortEnds=ends.FindAll(i=>Math.Abs(lengths[(i+count-1)%count]-.5*scale)<=tol &&
     Math.Abs(lengths[(i+1)%count]-.5*scale)<=tol);
    var longEnds=ends.FindAll(i=>!shortEnds.Contains(i));
    if(shortEnds.Count==2 && (shortEnds[0]+6)%count==shortEnds[1] &&
       longEnds.TrueForAll(i=>lengths[(i+count-1)%count]>=3*scale-tol &&
        Math.Abs(lengths[(i+count-1)%count]-lengths[(i+1)%count])<=tol) &&
       Math.Abs(lengths[(longEnds[0]+count-1)%count]-lengths[(longEnds[1]+count-1)%count])<=tol) {
     foreach(int end in shortEnds){shortShoulders.Add(end);shortShoulders.Add((end+1)%count);}
    }
   }
   double radius=(kind==0?0.9:1.2)*scale;var edits=new double[n];int added=0,kept=0;
   for(int i=0;i<count;i++)if(turns[i]>0 && !shortShoulders.Contains(i)) {
    var corner=corners[i];
    if(corner.ExistingRadius>0) {
     if(Math.Abs(corner.ExistingRadius-radius)>tol)
      return new EngineResult{Completed=true,Note="跳过：等宽十字/T形存在不同于本规则的既有圆角，保留原形。"};
     kept++;
    }else {edits[corner.RawIndex]=radius;added++;}
   }
   if(added==0)return new EngineResult{Completed=true,Note="跳过：等宽十字/T形已完成目标圆角。"};
   string note=shortShoulders.Count==0?"": " 对称0.5mm短肩及其端角保持。";
   return BuildBranchCorners(doc,parts,edits,radius,scale,string.Format("完成：等宽{0}形，宽{1}mm，凸角R{2}mm；新增{3}角、保留{4}角，凹角保持。",cross?"十字":"T",new double[]{2,2.5,3,4}[kind],radius/scale,added,kept)+note);
  }
  static EngineResult PlanOffsetCross(RhinoDoc doc,List<Curve> parts,List<BranchCorner> corners,Vector3d[] directions,double[] lengths,double[] turns,double scale) {
   double tol=doc.ModelAbsoluteTolerance;var faces=new List<int>();
   for(int i=0;i<12;i++)if(turns[i]>0 && turns[(i+1)%12]>0)faces.Add(i);
   if(faces.Count!=4)return null;
   int faceKind=-1;bool uniform=true;
   foreach(int f in faces){int m=Match(lengths[f],scale);if(m<0)return null;if(faceKind<0)faceKind=m;else if(m!=faceKind)uniform=false;}
   if(uniform)return null; // Preserve the established uniform-width cross rule.
   int kind=-1;double radius=0;
   foreach(int f in faces) {
    double depth=lengths[(f+11)%12];if(Math.Abs(depth-lengths[(f+1)%12])>tol)return null;
    int opposite=-1;
    foreach(int g in faces)if(g!=f && directions[f]*directions[g]<-0.999999){opposite=g;break;}
    if(opposite<0)return null;
    if(Math.Abs(lengths[f]-lengths[opposite])>tol)return null;
    double mean=(depth+lengths[(opposite+11)%12])/2;int m=Match(mean,scale);
    if(m<0 || m==1 || Math.Abs(mean-new double[]{2,2.5,3,4}[m]*scale)>tol || (kind>=0 && kind!=m))return null;
    kind=m;radius=(m==0?.5:m==2?.7:1)*scale;
    if(Math.Abs(depth-mean)>radius/2+tol)return null;
   }
   var edits=new double[parts.Count];int added=0,kept=0;
   foreach(var c in corners) {
    int i=corners.IndexOf(c);if(turns[i]<0)continue;
    if(c.ExistingRadius>0){if(Math.Abs(c.ExistingRadius-radius)>tol)return null;kept++;}
    else{edits[c.RawIndex]=radius;added++;}
   }
   if(added==0)return new EngineResult{Completed=true,Note="跳过：非等宽十字凸台已完成目标圆角。"};
   return BuildBranchCorners(doc,parts,edits,radius,scale,string.Format("完成：非等宽十字凸台，对侧伸出量平均{0}mm，R{1}mm；新增{2}角、保留{3}角，保留实际偏心和尺寸。",new double[]{2,2.5,3,4}[kind],radius/scale,added,kept));
  }
  static EngineResult BuildBranchCorners(RhinoDoc doc,List<Curve> parts,double[] edits,double radius,double scale,string note) {
   int n=parts.Count;double tol=doc.ModelAbsoluteTolerance;
   int adjusted=0;var limited=(double[])edits.Clone();
   for(int i=0;i<n;i++)if(parts[i].IsLinear(tol)) {
    int next=(i+1)%n;double length=parts[i].GetLength();
    if(edits[i]+edits[next]<length-tol && (!parts[(i+n-1)%n].IsLinear(tol) || !parts[next].IsLinear(tol)))continue;
    LimitRadius(limited,i,next,length,tol);
   }
   for(int i=0;i<n;i++)if(limited[i]<edits[i]) {
    if(limited[i]<=tol)throw new GeometryIssue("十字/T形短边小于有效加工公差。",parts[i].PointAtStart);
    adjusted++;
   }
   edits=limited;
   for(int i=0;i<n;i++)if(parts[i].IsLinear(tol) && edits[i]+edits[(i+1)%n]>=parts[i].GetLength()-tol)
    throw new GeometryIssue("十字/T形短边空间不足，R圆角将相撞。",parts[i].PointAtStart);
   var output=new PolyCurve();
   try {
    for(int i=0;i<n;i++) {
     int prev=(i+n-1)%n,next=(i+1)%n;var part=parts[i];
     if(edits[i]>0) {
      double r=edits[i];
      var vertex=part.PointAtStart;var incoming=beforeVector(parts[prev]);var outgoing=beforeVector(part);
      var start=vertex-incoming*r;var end=vertex+outgoing*r;
      var center=vertex-incoming*r+outgoing*r;var middle=(start-center)+(end-center);middle.Unitize();
      var arc=new Arc(start,center+middle*r,end);
      if(Math.Abs(arc.Radius-r)>tol)throw new GeometryIssue("十字/T形圆角半径检查失败。",vertex);
      using(var piece=new ArcCurve(arc))if(!output.Append(piece))throw new InvalidOperationException("十字/T形圆角连接失败。");
     }
     if(part.IsLinear(tol)) {
      var direction=beforeVector(part);
      using(var line=new LineCurve(part.PointAtStart+direction*edits[i],part.PointAtEnd-direction*edits[next]))
       if(!output.Append(line))throw new InvalidOperationException("十字/T形边线连接失败。");
     }else if(!output.Append(part))throw new InvalidOperationException("既有圆角保留失败。");
    }
    ValidateOutput(output,scale,tol);
    return new EngineResult{Curve=output,Note=note+(adjusted==0?"":string.Format(" {0} 个短边端角按边长40%调整。",adjusted))};
   }catch{output.Dispose();throw;}
  }
  static Vector3d beforeVector(Curve part) {var v=part.PointAtEnd-part.PointAtStart;v.Unitize();return v;}
 }
}
