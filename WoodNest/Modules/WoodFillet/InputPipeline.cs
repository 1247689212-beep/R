using System;
using System.Collections.Generic;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace WoodFilletR13 {
 internal sealed class SourceCurve : IDisposable {
  public Curve Curve;public string Error;public List<RhinoObject> Originals=new List<RhinoObject>();
  public void Dispose(){if(Curve!=null)Curve.Dispose();}
 }
 internal sealed class CurveGroup {
  public List<SourceCurve> Sources=new List<SourceCurve>();public List<Point3d> Problems=new List<Point3d>();public string Error;public int Repaired;
 }
 internal sealed class DisjointSet {
  int[] parent,size;
  public DisjointSet(int n){parent=new int[n];size=new int[n];for(int i=0;i<n;i++){parent[i]=i;size[i]=1;}}
  public int Find(int a){while(parent[a]!=a){parent[a]=parent[parent[a]];a=parent[a];}return a;}
  public void Union(int a,int b){a=Find(a);b=Find(b);if(a==b)return;if(size[a]<size[b]){int t=a;a=b;b=t;}parent[b]=a;size[a]+=size[b];}
 }
 internal static class InputPipeline {
  public static bool Duplicate(Curve a,Curve b,double tol) {
   if(Math.Abs(a.GetLength()-b.GetLength())>tol)return false;
   var boxA=a.GetBoundingBox(true);var boxB=b.GetBoundingBox(true);
   if(boxA.Min.DistanceTo(boxB.Min)>tol || boxA.Max.DistanceTo(boxB.Max)>tol)return false;
   if(a.IsLinear(tol) && b.IsLinear(tol)) {
    return (a.PointAtStart.DistanceTo(b.PointAtStart)<=tol && a.PointAtEnd.DistanceTo(b.PointAtEnd)<=tol)
      || (a.PointAtStart.DistanceTo(b.PointAtEnd)<=tol && a.PointAtEnd.DistanceTo(b.PointAtStart)<=tol);
   }
   Circle ca,cb;
   if(a.TryGetCircle(out ca,tol) && b.TryGetCircle(out cb,tol))
    return ca.Center.DistanceTo(cb.Center)<=tol && Math.Abs(ca.Radius-cb.Radius)<=tol &&
     Math.Abs(ca.Plane.Normal*cb.Plane.Normal)>1-1e-10;
   using(var na=a.ToNurbsCurve())using(var nb=b.ToNurbsCurve()) {
    na.Domain=new Interval(0,1);nb.Domain=new Interval(0,1);
    if(NurbsCurve.IsDuplicate(na,nb,true,tol))return true;
    nb.Reverse();nb.Domain=new Interval(0,1);if(NurbsCurve.IsDuplicate(na,nb,true,tol))return true;
   }
   if(a.IsClosed!=b.IsClosed)return false;
   using(var hits=Rhino.Geometry.Intersect.Intersection.CurveCurve(a,b,tol,tol)) {
    if(hits==null)return false;
    double coveredA=0,coveredB=0;
    foreach(var hit in hits)if(hit.IsOverlap){
     var spanA=hit.OverlapA;spanA.MakeIncreasing();
     var spanB=hit.OverlapB;spanB.MakeIncreasing();
     coveredA+=a.GetLength(spanA);coveredB+=b.GetLength(spanB);
    }
    return Math.Abs(a.GetLength()-coveredA)<=tol && Math.Abs(b.GetLength()-coveredB)<=tol;
   }
  }
  public static List<SourceCurve> Deduplicate(List<RhinoObject> objects,double tol,Action tick,out int count,double cleanTolerance) {
   var result=new List<SourceCurve>();count=0;
   try {using(var tree=new RTree()) {
    foreach(var obj in objects) {
     tick();var original=obj.Geometry as Curve;if(original==null)continue;
     Curve c=null;
     try {
      c=WoodNest.MachiningCurves.CleanCopy(original,cleanTolerance,true);
      if(c==null)throw new InvalidOperationException("曲线投影或清洗后无效。");
      var candidates=new List<int>();var center=c.GetBoundingBox(true).Center;
      tree.Search(new Sphere(center,2*tol),(sender,e)=>candidates.Add(e.Id));
      int duplicate=-1;
      foreach(int j in candidates) {
       var previous=result[j].Originals[0].Attributes;var current=obj.Attributes;
       if(previous.LayerIndex!=current.LayerIndex || previous.GetUserString(WoodNest.MachiningCurves.PartKey)!=current.GetUserString(WoodNest.MachiningCurves.PartKey))continue;
       if(Duplicate(c,result[j].Curve,tol)){duplicate=j;break;}
      }
      if(duplicate>=0){result[duplicate].Originals.Add(obj);count++;}
      else {var item=new SourceCurve{Curve=c};item.Originals.Add(obj);tree.Insert(center,result.Count);result.Add(item);c=null;}
     }catch(Exception ex) {
      if(!(ex is InvalidOperationException) && !(ex is ArgumentException))throw;
      var invalid=new SourceCurve{Curve=original.DuplicateCurve(),Error=ex.Message};invalid.Originals.Add(obj);result.Add(invalid);
     }finally{if(c!=null)c.Dispose();}
    }
   }}catch{foreach(var item in result)item.Dispose();throw;}
   return result;
  }
  public static List<CurveGroup> Group(List<SourceCurve> sources,double tol,Action tick) {
   int n=sources.Count;var ds=new DisjointSet(n);var ends=new DisjointSet(2*n);var points=new Point3d[2*n];
   using(var tree=new RTree()) {
    for(int i=0;i<n;i++) {
     if(sources[i].Error!=null || sources[i].Curve.IsClosed)continue;
     points[2*i]=sources[i].Curve.PointAtStart;points[2*i+1]=sources[i].Curve.PointAtEnd;
     tree.Insert(points[2*i],2*i);tree.Insert(points[2*i+1],2*i+1);
    }
    for(int i=0;i<n;i++) {
     tick();if(sources[i].Error!=null || sources[i].Curve.IsClosed)continue;
     for(int k=0;k<2;k++) {
      int end=2*i+k;
      tree.Search(new Sphere(points[end],tol),(sender,e)=>{if(e.Id==end)return;ends.Union(end,e.Id);ds.Union(i,e.Id/2);});
     }
    }
   }
   var dict=new Dictionary<int,CurveGroup>();
   for(int i=0;i<n;i++){int root=ds.Find(i);CurveGroup g;if(!dict.TryGetValue(root,out g)){g=new CurveGroup();dict.Add(root,g);}g.Sources.Add(sources[i]);if(sources[i].Error!=null)g.Error=sources[i].Error;}
   var clusters=new Dictionary<int,List<int>>();
   for(int i=0;i<n;i++)if(sources[i].Error==null && !sources[i].Curve.IsClosed)for(int k=0;k<2;k++) {
    int end=2*i+k,root=ends.Find(end);List<int> list;if(!clusters.TryGetValue(root,out list)){list=new List<int>();clusters.Add(root,list);}list.Add(end);
   }
   foreach(var list in clusters.Values) {
    tick();var g=dict[ds.Find(list[0]/2)];var location=points[list[0]];
    if(list.Count==1){g.Error="端点未闭合：断口超过文档公差，未自动跨接。";g.Problems.Add(location);}
    if(list.Count>2){g.Error="端点分叉：同一点连接超过两条线，需移除辅助线/重叠结构。";g.Problems.Add(location);}
    if(list.Count==2 && points[list[0]].DistanceTo(points[list[1]])>tol){g.Error="端点聚合超过允许公差。";g.Problems.Add(location);}
    if(list.Count==2 && points[list[0]].DistanceTo(points[list[1]])>1e-12) {
     Point3d p=points[list[0]]+(points[list[1]]-points[list[0]])*0.5;
     var ca=sources[list[0]/2].Curve;var cb=sources[list[1]/2].Curve;
     if(ca.IsLinear(tol) && cb.IsLinear(tol)) {
      var a=new Line(ca.PointAtStart,ca.PointAtEnd);var b=new Line(cb.PointAtStart,cb.PointAtEnd);double ta,tb;
      if(Rhino.Geometry.Intersect.Intersection.LineLine(a,b,out ta,out tb)) {
       var intersection=a.PointAt(ta);
       if(intersection.DistanceTo(b.PointAt(tb))<=tol && intersection.DistanceTo(points[list[0]])<=tol && intersection.DistanceTo(points[list[1]])<=tol)p=intersection;
      }
     }
     foreach(int end in list) {
      bool ok=end%2==0?sources[end/2].Curve.SetStartPoint(p):sources[end/2].Curve.SetEndPoint(p);
      if(!ok){g.Error="公差内断口无法在副本上闭合，源线未修改。";g.Problems.Add(p);}
     }
     g.Repaired++;
    }
   }
   // Report the two ends of a gap without snapping distant geometry together.
   return new List<CurveGroup>(dict.Values);
  }
 }
}
