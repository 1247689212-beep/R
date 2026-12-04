using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  internal enum FeatureChoice { Automatic=0,Keep=1,Tabs=2,CrossSlot=3,Review=4 }
  internal sealed class LocalRole {
   public FeatureChoice Choice;public Point3d[] Anchors;
  }
  internal sealed class FeatureReview {
   public Point3d Location;public string Reason;
  }
  internal sealed class FeatureCandidate {
   public int Start,Kind,BeforeEdge,AfterEdge;public bool Reduced,Twin,Explicit;public FeatureChoice Choice,Requested;
   public Point3d[] Anchors;public int[] Claims;public double Width,Depth;public string Reason;
   public double BeforeLength,AfterLength,FrontUse;
   public Point3d Location {get{return Anchors[1]+(Anchors[2]-Anchors[1])*.5;}}
  }
  internal const string LocalRolesKey="WF.LocalRoles.v1";
  static List<FeatureCandidate> DetectCandidates(List<Curve> parts,bool[] line,double[] len,Vector3d[] u,double[] turns,double scale,double tol) {
   int n=parts.Count;var result=new List<FeatureCandidate>();
   for(int i=0;i<n;i++) {
    int j=(i+1)%n,k=(i+2)%n,l=(i+3)%n,prev=(i+n-1)%n;
    if(!line[prev] || !line[i] || !line[j] || !line[k] || !line[l])continue;
    if(turns[i]<.999999 || turns[j]>-.999999 || turns[k]>-.999999 || turns[l]<.999999)continue;
    if(Math.Abs(u[i]*u[j])>1e-7 || Math.Abs(u[j]*u[k])>1e-7 || u[i]*u[k]>-.999999 || u[prev]*u[l]<.999999 || Math.Abs(len[i]-len[k])>tol)continue;
    bool twin=IsTwinTabGap(i,parts,line,len,u,turns,scale,tol),reduced=false;int kind=Match(len[j],scale);
    if(kind<0 && Math.Abs(len[j]/scale-2.8)<=.08){kind=2;reduced=true;}
    if(kind<0 && Math.Abs(len[j]/scale-3.8)<=.08){kind=3;reduced=true;}
    if(kind<0 && !twin)continue;
    var claims=new List<int>{i,j,k,l};if(twin){claims.Add(prev);claims.Add((l+1)%n);claims.Add((i+n-2)%n);claims.Add((l+2)%n);}
    result.Add(new FeatureCandidate{Start=i,Kind=kind,Reduced=reduced,Twin=twin,Choice=twin?FeatureChoice.Tabs:FeatureChoice.CrossSlot,
     Anchors=new Point3d[]{parts[i].PointAtStart,parts[j].PointAtStart,parts[k].PointAtStart,parts[l].PointAtStart},Claims=claims.ToArray(),Width=len[j],Depth=len[i],
     BeforeEdge=prev,AfterEdge=l,BeforeLength=len[prev],AfterLength=len[l],FrontUse=(kind>=2 && !reduced?.2:.3)*scale,
     Reason=twin?"完整成对凸台返回同一根部，采用已确认的凸台优先规则。":"平行等深侧壁及相对直肩匹配交叉槽规格。"});
   }return result;
  }
  static List<FeatureCandidate> CollectCandidates(RhinoDoc doc,Curve curve,double scale) {
   CheckSimple(curve,doc.ModelAbsoluteTolerance);var parts=new List<Curve>();
   try {
    ProfileParts(curve,parts);MergeStraight(parts,doc.ModelAbsoluteTolerance);int n=parts.Count;
    Plane plane;curve.TryGetPlane(out plane,doc.ModelAbsoluteTolerance);double sign=curve.ClosedCurveOrientation(plane)==CurveOrientation.Clockwise?-1:1;
    var line=new bool[n];var length=new double[n];var u=new Vector3d[n];var turns=new double[n];
    for(int i=0;i<n;i++){line[i]=parts[i].IsLinear(doc.ModelAbsoluteTolerance);length[i]=parts[i].GetLength();u[i]=parts[i].PointAtEnd-parts[i].PointAtStart;u[i].Unitize();turns[i]=Vector3d.CrossProduct(parts[(i+n-1)%n].TangentAtEnd,parts[i].TangentAtStart)*plane.Normal*sign;}
    return DetectCandidates(parts,line,length,u,turns,scale,doc.ModelAbsoluteTolerance);
   }finally{foreach(var p in parts)p.Dispose();}
  }
  static bool MatchAnchors(Point3d[] a,Point3d[] b,double tol) {
   if(a==null || b==null || a.Length!=4 || b.Length!=4)return false;
   bool forward=true,backward=true;for(int i=0;i<4;i++){forward&=a[i].DistanceTo(b[i])<=tol;backward&=a[i].DistanceTo(b[3-i])<=tol;}return forward || backward;
  }
  static void DecideCandidates(List<FeatureCandidate> candidates,List<LocalRole> roles,double tol) {
   if(roles!=null)foreach(var role in roles) {
    FeatureCandidate match=null;int matches=0;foreach(var c in candidates)if(MatchAnchors(c.Anchors,role.Anchors,tol)){match=c;matches++;}
    if(matches!=1)throw new InvalidOperationException("局部用途标记与当前轮廓不匹配；轮廓可能已移动、修改或删除特征，请重新设置或清除局部用途。");
    if(match.Explicit && match.Requested!=role.Choice)throw new InvalidOperationException("同一局部存在相互冲突的用途标记，请重新设置。");
    match.Explicit=true;match.Requested=role.Choice;match.Choice=role.Choice;
    if(role.Choice==FeatureChoice.Tabs && !match.Twin){match.Choice=FeatureChoice.Review;match.Reason="指定为凸台，但没有完整成对凸台证据，未强行套用尺寸。";}
    else match.Reason="用户局部用途："+ChoiceName(role.Choice)+"。";
   }
   var conflicts=new HashSet<FeatureCandidate>();
   for(int i=0;i<candidates.Count;i++)for(int j=i+1;j<candidates.Count;j++) {
    var a=candidates[i];var b=candidates[j];if((a.Choice==FeatureChoice.Tabs && b.Choice==FeatureChoice.Tabs) || (a.Choice==FeatureChoice.Keep && b.Choice==FeatureChoice.Keep))continue;
    bool overlaps=false;foreach(int x in a.Claims)foreach(int y in b.Claims)if(x==y)overlaps=true;
    if(a.Choice==FeatureChoice.CrossSlot && b.Choice==FeatureChoice.CrossSlot) {
     if(a.AfterEdge==b.BeforeEdge && a.FrontUse+b.FrontUse>=a.AfterLength-2*tol)overlaps=true;
     if(b.AfterEdge==a.BeforeEdge && a.FrontUse+b.FrontUse>=b.AfterLength-2*tol)overlaps=true;
    }
    if(overlaps){conflicts.Add(a);conflicts.Add(b);}
   }
   foreach(var c in conflicts){c.Choice=FeatureChoice.Review;c.Reason="相邻候选争用同一边界，保留冲突区；需要明确局部用途或调整设计。";}
  }
  static string ChoiceName(FeatureChoice choice) {return choice==FeatureChoice.Tabs?"凸台":choice==FeatureChoice.CrossSlot?"交叉槽":choice==FeatureChoice.Keep?"保持":choice==FeatureChoice.Review?"待确认":"自动";}
  static string DecisionText(List<FeatureCandidate> list,double scale) {
   var text=new StringBuilder();int number=0;foreach(var c in list)text.AppendFormat(CultureInfo.InvariantCulture,"特征{0}：{1}；宽{2:F4}mm，深{3:F4}mm；位置{4}；{5}\n",++number,ChoiceName(c.Choice),c.Width/scale,c.Depth/scale,c.Location,c.Reason);return text.ToString();
  }
  static string SerializeRoles(List<LocalRole> roles) {
   var text=new StringBuilder();foreach(var r in roles){text.Append((int)r.Choice);foreach(var p in r.Anchors)text.AppendFormat(CultureInfo.InvariantCulture,";{0:R},{1:R},{2:R}",p.X,p.Y,p.Z);text.Append('\n');}return text.ToString();
  }
  static List<LocalRole> ParseRoles(string value) {
   var roles=new List<LocalRole>();if(string.IsNullOrWhiteSpace(value))return roles;
   if(value.Length>65536)throw new InvalidOperationException("局部用途标记过长，请清除后重设。");
   foreach(string row in value.Split(new char[]{'\n'},StringSplitOptions.RemoveEmptyEntries)) {
    if(string.IsNullOrWhiteSpace(row))continue;
    var cells=row.Trim().Split(';');int choice;if(cells.Length!=5 || !int.TryParse(cells[0],out choice) || choice<1 || choice>3)throw new InvalidOperationException("局部用途标记格式无效，请清除后重设。");
    var anchors=new Point3d[4];for(int i=0;i<4;i++){var xyz=cells[i+1].Split(',');double x,y,z;if(xyz.Length!=3 || !double.TryParse(xyz[0],NumberStyles.Float,CultureInfo.InvariantCulture,out x) || !double.TryParse(xyz[1],NumberStyles.Float,CultureInfo.InvariantCulture,out y) || !double.TryParse(xyz[2],NumberStyles.Float,CultureInfo.InvariantCulture,out z))throw new InvalidOperationException("局部用途坐标无效。");anchors[i]=new Point3d(x,y,z);if(!anchors[i].IsValid)throw new InvalidOperationException("局部用途坐标无效。");}
    roles.Add(new LocalRole{Choice=(FeatureChoice)choice,Anchors=anchors});
   }return roles;
  }
  static EngineResult ReviewOnly(Curve original,string reason) {
   var r=new EngineResult{Note="待确认："+reason};r.Reviews.Add(new FeatureReview{Location=original.GetBoundingBox(true).Center,Reason=reason});return r;
  }
  internal static EngineResult ProcessWithRoles(RhinoDoc doc,Curve curve,double scale,string value) {
   return ProcessWithOptions(doc,curve,scale,value,ProcessingSettings.Automatic);
  }
  internal static EngineResult ProcessWithOptions(RhinoDoc doc,Curve curve,double scale,string value,ProcessingSettings settings) {
   CheckSimple(curve,doc.ModelAbsoluteTolerance);
   List<LocalRole> roles;
   try{roles=ParseRoles(value);if(roles.Count>0){var list=CollectCandidates(doc,curve,scale);DecideCandidates(list,roles,doc.ModelAbsoluteTolerance);}}
   catch(InvalidOperationException e){return ReviewOnly(curve,e.Message);}
   return ProcessGeometryCore(doc,curve,scale,64,roles,settings);
  }
 }
}
