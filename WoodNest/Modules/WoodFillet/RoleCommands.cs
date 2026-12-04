using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static double CandidatePickDistance(FeatureCandidate c,Point3d pick) {
   double distance=double.MaxValue;for(int i=0;i<3;i++){var a=c.Anchors[i];var v=c.Anchors[i+1]-a;double length=v*v;double t=length>0?Math.Max(0,Math.Min(1,((pick-a)*v)/length)):0;distance=Math.Min(distance,pick.DistanceTo(a+v*t));}return distance;
  }
  internal static Result InspectLocalRoles(RhinoDoc doc,bool edit) {
   RhinoObject obj;Point3d pick;
   using(var go=new GetObject()) {
    go.SetCommandPrompt(edit?"单击要设置局部用途的闭合轮廓（分段线请先Join）":"选择要只读检查的闭合轮廓");
    go.GeometryFilter=ObjectType.Curve;go.SubObjectSelect=false;go.Get();if(go.CommandResult()!=Result.Success)return go.CommandResult();
    obj=go.Object(0).Object();pick=go.Object(0).SelectionPoint();
   }
   var curve=obj.Geometry as Curve;if(curve==null || !curve.IsClosed){RhinoApp.WriteLine("局部用途命令需要一条闭合曲线；分段轮廓请先Join。主加工命令仍支持自动拼接。");return Result.Failure;}
   double scale=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem);if(scale<=0 || doc.ModelUnitSystem==UnitSystem.None || doc.ModelUnitSystem==UnitSystem.CustomUnits)return Result.Failure;
   try {
    var candidates=CollectCandidates(doc,curve,scale);var roles=ParseRoles(obj.Attributes.GetUserString(LocalRolesKey));
    try{DecideCandidates(candidates,roles,doc.ModelAbsoluteTolerance);}catch(InvalidOperationException e){
     RhinoApp.WriteLine("现有标记待确认："+e.Message);
     if(edit){RhinoApp.WriteLine("请先用WoodFilletRoleClear清除失效标记，再重新设置。");return Result.Failure;}
     candidates=CollectCandidates(doc,curve,scale);RhinoApp.WriteLine("以下仅列出自动候选参考，失效标记没有生效。");
    }
    LastReport="WoodFillet "+Version+" 局部候选检查（未改变曲线）\n"+DecisionText(candidates,scale);RhinoApp.WriteLine(LastReport);
    if(candidates.Count==0){RhinoApp.WriteLine("未发现未加工的直线U形/成对凸台候选；本命令暂不设置曲肩、圆孔或整件类型。");return Result.Nothing;}
    if(!edit)return Result.Success;
    int chosen=1;if(pick.IsValid){double best=double.MaxValue;for(int i=0;i<candidates.Count;i++){double d=CandidatePickDistance(candidates[i],pick);if(d<best){best=d;chosen=i+1;}}}
    if(candidates.Count>1){var result=RhinoGet.GetInteger("候选编号（见上方位置/尺寸列表）",false,ref chosen,1,candidates.Count);if(result!=Result.Success)return result;}
    int role=0;var answer=RhinoGet.GetInteger("用途编号：0=自动，1=保持，2=凸台，3=交叉槽",false,ref role,0,3);if(answer!=Result.Success)return answer;
    var selected=candidates[chosen-1];roles.RemoveAll(r=>MatchAnchors(r.Anchors,selected.Anchors,doc.ModelAbsoluteTolerance));
    if(role>0)roles.Add(new LocalRole{Choice=(FeatureChoice)role,Anchors=selected.Anchors});
    using(var attrs=obj.Attributes.Duplicate()) {
     attrs.SetUserString(LocalRolesKey,roles.Count==0?null:SerializeRoles(roles));attrs.SetUserString("WF.ResultHash",null);
     if(!doc.Objects.ModifyAttributes(obj.Id,attrs,true))throw new InvalidOperationException("无法保存局部用途标记。");
    }
    RhinoApp.WriteLine("第{0}处已设为{1}。曲线几何未改变；运行WoodFilletR13应用。用途不会绕过结构、尺寸和空间检查。",chosen,ChoiceName((FeatureChoice)role));return Result.Success;
   }catch(Exception e){RhinoApp.WriteLine(e.Message);return Result.Failure;}
  }
  internal static Result ClearLocalRoles(RhinoDoc doc) {
   using(var go=new GetObject()) {
    go.SetCommandPrompt("选择要清除局部用途标记的曲线，回车完成");go.GeometryFilter=ObjectType.Curve;go.SubObjectSelect=false;
    go.GetMultiple(1,0);if(go.CommandResult()!=Result.Success)return go.CommandResult();int count=0;
    for(int i=0;i<go.ObjectCount;i++) {
     var obj=go.Object(i).Object();if(string.IsNullOrEmpty(obj.Attributes.GetUserString(LocalRolesKey)))continue;
     using(var attrs=obj.Attributes.Duplicate()){attrs.SetUserString(LocalRolesKey,null);attrs.SetUserString("WF.ResultHash",null);if(doc.Objects.ModifyAttributes(obj.Id,attrs,true))count++;}
    }
    RhinoApp.WriteLine("已清除{0}个对象的局部用途；几何不变，下次加工使用自动规则。",count);return Result.Success;
   }
  }
 }
 [System.Runtime.InteropServices.Guid("0e6174a0-5606-4e86-8bf6-c362b08389c5")]
 public sealed class WoodFilletInspectCommand:Command {
  public override string EnglishName{get{return "WoodFilletInspect";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.InspectLocalRoles(doc,false);}
 }
 [System.Runtime.InteropServices.Guid("00f7278f-cf7b-4768-a46b-c207f1a396a5")]
 public sealed class WoodFilletRoleCommand:Command {
  public override string EnglishName{get{return "WoodFilletRole";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.InspectLocalRoles(doc,true);}
 }
 [System.Runtime.InteropServices.Guid("784b82f1-eb53-4d30-a470-46276dc29118")]
 public sealed class WoodFilletRoleClearCommand:Command {
  public override string EnglishName{get{return "WoodFilletRoleClear";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.ClearLocalRoles(doc);}
 }
}
