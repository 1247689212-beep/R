using System;
using System.Collections.Generic;
using System.Linq;
using Rhino;
using Rhino.Geometry;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static EngineResult RectangularRelief(RhinoDoc doc,Curve original,double scale,ProcessingSettings settings) {
   double tol=doc.ModelAbsoluteTolerance;var parts=new List<Curve>();
   try {
    ProfileParts(original,parts);MergeStraight(parts,tol);
    if(parts.Count!=4)return null;
    var u=new Vector3d[4];var p=new Point3d[4];var len=new double[4];
    for(int i=0;i<4;i++) {
     if(!parts[i].IsLinear(tol))return null;
     p[i]=parts[i].PointAtStart;u[i]=parts[i].PointAtEnd-p[i];len[i]=u[i].Length;
     if(!u[i].Unitize())return null;
    }
    if(IsTwoMillimeterSquare(len[0],len[1],scale,tol) || Match(Math.Min(len[0],len[1]),scale)<0)return null;
    for(int i=0;i<4;i++)if(Math.Abs(u[i]*u[(i+1)%4])>1e-7 || Math.Abs(len[i]-len[(i+2)%4])>tol)return null;
    double radius=(settings.RadiusMm>0?settings.RadiusMm:.5)*scale,shortest=len.Min();
    if(shortest<2*radius-tol)radius=.4*shortest;
    if(radius<=tol)return null;
    var output=new PolyCurve();
    try {
     for(int i=0;i<4;i++) {
      var incoming=u[(i+3)%4];var outgoing=u[i];var radial=incoming-outgoing;radial.Unitize();
      using(var arc=new ArcCurve(new Arc(p[i]-incoming*radius,p[i]+radial*radius,p[i]+outgoing*radius)))
       if(!output.Append(arc))throw new GeometryIssue("独立矩形卡口的避空角构造失败。",p[i]);
      using(var line=new LineCurve(p[i]+outgoing*radius,p[(i+1)%4]-outgoing*radius))
       if(!output.Append(line))throw new GeometryIssue("独立矩形卡口直边连接失败。",p[i]);
     }
     ValidateOutput(output,scale,tol);
     return new EngineResult{Curve=output,Kind="RelievedSlot",Note="完成：已确认矩形内孔的四角避空。"};
    }catch{output.Dispose();throw;}
   }finally{foreach(var part in parts)part.Dispose();}
  }
 }
}
