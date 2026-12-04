using System;
using System.Collections.Generic;
using System.Globalization;
using Rhino;
using Rhino.Commands;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  internal sealed class ProcessingSettings {
   public readonly bool FourMmR08;
   public readonly double SlotOffsetMm;
   public readonly double RadiusMm;
   public readonly bool Relief,InnerRound;
   internal ProcessingSettings(bool enabled,double slotOffsetMm=0):this(enabled,slotOffsetMm,0,false) {}
   internal ProcessingSettings(bool enabled,double slotOffsetMm,double radiusMm,bool relief):this(enabled,slotOffsetMm,radiusMm,relief?2:0) {}
   internal ProcessingSettings(bool enabled,double slotOffsetMm,double radiusMm,int cornerMode) {
    if(double.IsNaN(slotOffsetMm) || double.IsInfinity(slotOffsetMm))throw new ArgumentOutOfRangeException("slotOffsetMm");
    FourMmR08=enabled;SlotOffsetMm=slotOffsetMm;RadiusMm=radiusMm;Relief=cornerMode==2;InnerRound=cornerMode==1;
   }
   public static readonly ProcessingSettings Automatic=new ProcessingSettings(false);
   public static readonly ProcessingSettings FourMmPreset=new ProcessingSettings(true);
   public string Key{get{return (FourMmR08?"Straight4R08":"Auto")+
    (SlotOffsetMm==0?"":"/"+SlotOffsetMm.ToString("R",CultureInfo.InvariantCulture))+
    (RadiusMm==0?"":"/R"+RadiusMm.ToString("R",CultureInfo.InvariantCulture))+(Relief?"/Relief":InnerRound?"/Round":"");}}
   public string Label{get{return (FourMmR08?"4mm独立矩形卡口四角R0.8；其他结构按原规则":"默认自动规格")+
    "；凹槽总宽补偿 "+SlotOffsetMm.ToString("+0.####;-0.####;0",CultureInfo.InvariantCulture)+" mm"+
    (Relief?"；卡口外扩避空角":InnerRound?"；普通内圆角":"；原卡口规格")+(RadiusMm>0?"；手动半径 "+RadiusMm+" mm":"");}}
  }
  internal static EngineResult ProcessWithPreset(RhinoDoc doc,Curve curve,double scale,bool enabled) {
   return ProcessGeometryCore(doc,curve,scale,64,null,enabled?ProcessingSettings.FourMmPreset:ProcessingSettings.Automatic);
  }
  static List<Curve> CurvatureParts(Curve original) {
   var pieces=new List<Curve>();
   using(var copy=original.DuplicateCurve()) {
    double first;if(!copy.GetNextDiscontinuity(Continuity.G2_continuous,copy.Domain.T0,copy.Domain.T1,out first))return pieces;
    if(!copy.ChangeClosedCurveSeam(first))return pieces;
    var cuts=new List<double>{copy.Domain.T0};double last=copy.Domain.T0,t;
    while(copy.GetNextDiscontinuity(Continuity.G2_continuous,last,copy.Domain.T1,out t)) {
     if(t<=last || t>=copy.Domain.T1)break;cuts.Add(t);last=t;if(cuts.Count>12)return pieces;
    }
    cuts.Add(copy.Domain.T1);
    try {
     // Trim explicit intervals: closed Split can wrap the first and last
     // components into a single curve spanning the original seam.
     for(int i=0;i<cuts.Count-1;i++){var part=copy.Trim(cuts[i],cuts[i+1]);if(part==null)throw new InvalidOperationException("圆角矩形曲率段无法读取。");pieces.Add(part);}
     return pieces;
    }catch{foreach(var part in pieces)part.Dispose();throw;}
   }
  }
  static EngineResult PlanRoundedFourPreset(RhinoDoc doc,Curve original,List<Curve> initial,double scale,ProcessingSettings settings) {
   if(!settings.FourMmR08)return null;
   var pieces=initial;bool owned=false;
   try {
    // A partially rounded whole NURBS still has sharp G1 breaks, but a
    // single G1 component can contain both a tangent line and an arc.
    // Recover G2 pieces whenever such a mixed component is present.
    bool decompose=pieces.Count==1;
    foreach(var part in pieces){Arc arc;if(!part.IsLinear(doc.ModelAbsoluteTolerance) && !part.TryGetArc(out arc,Math.Min(doc.ModelAbsoluteTolerance,1e-6*scale)))decompose=true;}
    if(decompose){pieces=CurvatureParts(original);owned=true;MergeStraight(pieces,doc.ModelAbsoluteTolerance);}
    if(pieces.Count<5 || pieces.Count>8)return null;
    double tol=doc.ModelAbsoluteTolerance,fit=Math.Min(tol,1e-6*scale);int n=pieces.Count,arcs=0;bool target=true;
    var corners=new List<Point3d>();
    for(int i=0;i<n;i++) {
     var before=pieces[(i+n-1)%n];var part=pieces[i];var after=pieces[(i+1)%n];
     if(part.IsLinear(tol)) {
      if(before.IsLinear(tol))corners.Add(part.PointAtStart);
     }else {
      Arc arc;
      if(!part.TryGetArc(out arc,fit) || Math.Abs(arc.Angle-Math.PI/2)>1e-6 || !before.IsLinear(tol) || !after.IsLinear(tol))return null;
      if(!TangentMatch(before.TangentAtEnd,part.TangentAtStart) || !TangentMatch(part.TangentAtEnd,after.TangentAtStart))return null;
      var a=new Line(before.PointAtStart,before.PointAtEnd);var b=new Line(after.PointAtStart,after.PointAtEnd);double ta,tb;
      if(!Intersection.LineLine(a,b,out ta,out tb))return null;var vertex=a.PointAt(ta);
      if(vertex.DistanceTo(b.PointAt(tb))>tol || Math.Abs(vertex.DistanceTo(part.PointAtStart)-arc.Radius)>tol || Math.Abs(vertex.DistanceTo(part.PointAtEnd)-arc.Radius)>tol)return null;
      corners.Add(vertex);arcs++;if(Math.Abs(arc.Radius-.8*scale)>tol)target=false;
     }
    }
    if(arcs==0 || corners.Count!=4)return null;
    var u=new Vector3d[4];var len=new double[4];
    for(int i=0;i<4;i++){u[i]=corners[(i+1)%4]-corners[i];len[i]=u[i].Length;if(len[i]<=tol || !u[i].Unitize())return null;}
    for(int i=0;i<4;i++)if(Math.Abs(u[i]*u[(i+1)%4])>Math.Max(1e-7,tol/Math.Max(len[i],len[(i+1)%4])))return null;
    if(u[0]*u[2]>-.999999 || u[1]*u[3]>-.999999)return null;
    int edge=len[0]<=len[1]?0:1;double width=(len[edge]+len[(edge+2)%4])/2,height=(len[(edge+1)%4]+len[(edge+3)%4])/2;
    if(Match(width,scale)!=3)return null;
    var sum=Vector3d.Zero;foreach(var point in corners)sum+=point-corners[0];var center=corners[0]+sum/4;
    var plane=new Plane(center,u[edge],-u[(edge+3)%4]);plane.Origin=plane.PointAt(-width/2,-height/2);
    for(int j=0;j<4;j++)if(plane.PointAt(j==1 || j==2?width:0,j>=2?height:0).DistanceTo(corners[(edge+j)%4])>tol)return null;
    if(arcs==4 && target)return new EngineResult{Completed=true,Kind="StraightSlot",Note="跳过：4mm独立圆角矩形已完成四角R0.8。"};
    var output=Slot(doc,plane,width,height,.8*scale,false);
    if(output==null)throw new GeometryIssue("4mm矩形卡口R0.8生成失败。",center);
    try{ValidateOutput(output,scale,tol);}catch{output.Dispose();throw;}
    return new EngineResult{Curve=output,Kind="StraightSlot",Note="完成：4mm独立矩形卡口四角R0.8；由直边/圆弧恢复矩形基准，保持宽度、长度、中心和所在平面。"};
   }finally{if(owned)foreach(var part in pieces)part.Dispose();}
  }
 }
 [System.Runtime.InteropServices.Guid("9b8bec7d-f15b-4b78-9412-4d56963f95ba")]
 public sealed class WoodFilletFourR08Command:Command {
  public override string EnglishName{get{return "WoodFillet4R08";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.RunOptimized(doc,mode,WoodFilletCommand.ProcessingSettings.FourMmPreset);}
 }
}
