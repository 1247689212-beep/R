using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  internal const string Version="v17.4";
  internal static string LastReport="尚无处理报告。";
  static Action workPulse;
  static void Pulse(){if(workPulse!=null)workPulse();}
  static IEnumerable<RhinoObject> Originals(CurveGroup group) {
   foreach(var source in group.Sources)foreach(var obj in source.Originals)yield return obj;
  }
  static int FindLayer(RhinoDoc doc,string name,bool archive) {
   string kind=archive?"archive":"diagnostic",baseName=name;int suffix=0,index;
   while((index=doc.Layers.FindByFullPath(name,-1))>=0) {
    if(doc.Layers[index].GetUserString("WF.LayerKind")==kind)return index;
    name=baseName+"_"+(++suffix);
   }
   using(var layer=new Layer()) {
    layer.Name=name;layer.Color=archive?Color.Gray:Color.OrangeRed;
    layer.SetUserString("WF.LayerKind",kind);
    layer.IsVisible=!archive;layer.IsLocked=false;
    return doc.Layers.Add(layer);
   }
  }
  static void LockArchive(RhinoDoc doc,bool locked) {
   foreach(var layer in doc.Layers)if(layer.GetUserString("WF.LayerKind")=="archive") {
    layer.IsLocked=locked;layer.IsVisible=false;
   }
  }
  internal static void ClearDiagnostics(RhinoDoc doc) {
   var ids=new List<Guid>();foreach(var obj in doc.Objects.GetObjectList(ObjectType.TextDot))
    if(obj.Attributes.GetUserString("WF.Diagnostic")=="1")ids.Add(obj.Id);
   foreach(var id in ids)doc.Objects.Delete(id,true);
  }
  static bool HasCurrentStamp(RhinoObject obj) {
   return HasCurrentStampForSettings(obj,ProcessingSettings.Automatic);
  }
  static bool HasCurrentStampForSettings(RhinoObject obj,ProcessingSettings settings) {
   string stamp=obj.Attributes.GetUserString("WF.ResultHash");
   var curve=obj.Geometry as Curve;
   return obj.Attributes.GetUserString("WF.Version")==Version && obj.Attributes.GetUserString("WF.NeedsReview")!="1"
    && obj.Attributes.GetUserString("WF.RadiusPreset")==settings.Key
    && obj.Attributes.GetUserString("WF.RolePolicyHash")==PolicyFingerprint(obj.Attributes.GetUserString(LocalRolesKey))
    && curve!=null && stamp!=null && stamp==CurveFingerprint(curve);
  }
  static string PolicyFingerprint(string value) {using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value??"")));}
  static string GroupRoles(CurveGroup group) {
   var text=new StringBuilder();foreach(var obj in Originals(group)){string value=obj.Attributes.GetUserString(LocalRolesKey);if(!string.IsNullOrWhiteSpace(value))text.AppendLine(value);}return text.ToString();
  }
  static void CacheUnchangedDecision(RhinoDoc doc,CurveGroup group,EngineResult result,ProcessingSettings settings) {
   if(!result.Completed || result.Reviews.Count>0 || string.IsNullOrWhiteSpace(result.Decisions) || group.Sources.Count!=1 || group.Sources[0].Originals.Count!=1)return;
   var obj=group.Sources[0].Originals[0];var curve=obj.Geometry as Curve;if(curve==null || !curve.IsClosed)return;
   using(var attrs=obj.Attributes.Duplicate()) {
    attrs.SetUserString("WF.Version",Version);attrs.SetUserString("WF.ResultHash",CurveFingerprint(curve));attrs.SetUserString("WF.RolePolicyHash",PolicyFingerprint(attrs.GetUserString(LocalRolesKey)));
    attrs.SetUserString("WF.FeatureDecisions",result.Decisions);attrs.SetUserString("WF.NeedsReview",null);
    attrs.SetUserString("WF.RadiusPreset",settings.Key);
    if(!doc.Objects.ModifyAttributes(obj.Id,attrs,true))RhinoApp.WriteLine("保持判定未缓存；几何未改变，局部用途标记仍保留。");
   }
  }
  // Rhino 7.0-compatible exact NURBS-data fingerprint. GeometryBase.DataCRC
  // did not exist until Rhino 7.20 and must not be referenced by this plugin.
  static string CurveFingerprint(Curve curve) {
   using(var nurbs=curve.ToNurbsCurve())using(var data=new MemoryStream()) {
    using(var writer=new BinaryWriter(data)) {
     writer.Write(nurbs.Degree);writer.Write(nurbs.Dimension);writer.Write(nurbs.IsRational);writer.Write(nurbs.IsClosed);
     writer.Write(nurbs.Domain.T0);writer.Write(nurbs.Domain.T1);writer.Write(nurbs.Points.Count);writer.Write(nurbs.Knots.Count);
     for(int i=0;i<nurbs.Points.Count;i++) {
      var point=nurbs.Points[i];writer.Write(point.Location.X);writer.Write(point.Location.Y);writer.Write(point.Location.Z);writer.Write(point.Weight);
     }
     for(int i=0;i<nurbs.Knots.Count;i++)writer.Write(nurbs.Knots[i]);writer.Flush();
     using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(data.ToArray()));
    }
   }
  }
  static Guid CommitResult(RhinoDoc doc,CurveGroup group,Curve result,string runId,string note,string kind,string decisions,string remainingRoles,bool needsReview,ProcessingSettings settings) {
   int archive=FindLayer(doc,"WoodFillet_源线备份",true);if(archive<0)throw new InvalidOperationException("无法创建源线备份层。");
   var originals=new List<RhinoObject>(Originals(group));
   var backups=new List<ObjectAttributes>();var ids=new List<string>();Guid output=Guid.Empty;
   foreach(var obj in originals)ids.Add(obj.Id.ToString());
   try {
    using(var attributes=originals[0].Attributes.Duplicate()) {
     attributes.SetUserString("WF.Version",Version);attributes.SetUserString("WF.Run",runId);
     attributes.SetUserString("WF.RadiusPreset",settings.Key);
     attributes.SetUserString("WF.SourceIds",string.Join(";",ids));attributes.SetUserString("WF.ResultCRC",null);attributes.SetUserString("WF.ResultHash",CurveFingerprint(result));
     attributes.SetUserString("WF.Rule",note);output=doc.Objects.AddCurve(result,attributes);
    }
    if(output==Guid.Empty)throw new InvalidOperationException("无法写入加工结果。");
    var stored=doc.Objects.FindId(output);
    using(var stamp=stored.Attributes.Duplicate()) {
     stamp.SetUserString("WF.ResultKind",kind);
     stamp.SetUserString("IsChamfered","1");
     stamp.SetUserString(LocalRolesKey,string.IsNullOrWhiteSpace(remainingRoles)?null:remainingRoles);
     stamp.SetUserString("WF.RolePolicyHash",PolicyFingerprint(stamp.GetUserString(LocalRolesKey)));
     stamp.SetUserString("WF.FeatureDecisions",string.IsNullOrWhiteSpace(decisions)?null:decisions);
     stamp.SetUserString("WF.NeedsReview",needsReview?"1":null);
     stamp.SetUserString("WF.ResultHash",CurveFingerprint((Curve)stored.Geometry));
     if(!doc.Objects.ModifyAttributes(output,stamp,true))throw new InvalidOperationException("无法记录加工状态。");
    }
    WoodNest.MachiningCurves.JoinGroup(doc,WoodNest.MachiningCurves.GroupOf(doc,originals[0]),new[]{output});
    foreach(var obj in originals) {
     backups.Add(obj.Attributes.Duplicate());
     using(var attributes=obj.Attributes.Duplicate()) {
      attributes.SetUserString("WF.OriginalLayer",doc.Layers[attributes.LayerIndex].Id.ToString());
      attributes.SetUserString("WF.ResultId",output.ToString());attributes.SetUserString("WF.Run",runId);attributes.LayerIndex=archive;
      if((!obj.IsHidden && !doc.Objects.Hide(obj.Id,true)) || !doc.Objects.ModifyAttributes(obj.Id,attributes,true))
       throw new InvalidOperationException("源线归档失败，已撤回该组结果。");
     }
    }
    return output;
   }catch {
    for(int i=0;i<backups.Count;i++){doc.Objects.ModifyAttributes(originals[i].Id,backups[i],true);doc.Objects.Show(originals[i].Id,true);}
    if(output!=Guid.Empty)doc.Objects.Delete(output,true);throw;
   }finally{foreach(var attributes in backups)attributes.Dispose();}
  }
  internal static Result RunOptimized(RhinoDoc doc,RunMode mode,ProcessingSettings settings) {
   WoodNest.MachiningCurves.RequireUiThread();
   RhinoApp.WriteLine("WoodFilletR13 "+Version+"：自动识别卡口/螺丝孔；圆孔直径2→1.55、3→2.55mm。");
   if(doc.ModelUnitSystem==UnitSystem.None || doc.ModelUnitSystem==UnitSystem.CustomUnits)return Result.Failure;
   double scale=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   if(scale<=0 || double.IsNaN(scale) || double.IsInfinity(scale) || tol<=0 || tol>0.01*scale) {
    RhinoApp.WriteLine("请使用标准长度单位，绝对公差不大于0.01mm等效值。");return Result.Failure;
   }
   var selected=new List<RhinoObject>();int auxiliary=0;
   var preferences=WoodNest.WoodNestPlugin.Preferences;
   var offset=new OptionDouble(preferences==null?settings.SlotOffsetMm:preferences.GetDouble("SlotOffset",0));
   var radius=new OptionDouble(preferences==null?settings.RadiusMm:preferences.GetDouble("Radius",0),0,10);
   int cornerMode=preferences==null?(settings.Relief?2:settings.InnerRound?1:0):Math.Max(0,Math.Min(2,preferences.GetInteger("CornerMode",0)));
   var radiusToggle=new OptionToggle(settings.FourMmR08 || (preferences!=null && preferences.GetBool("R08",false)),new Rhino.UI.LocalizeStringPair("Off","关"),new Rhino.UI.LocalizeStringPair("On","开"));
   try {using(var go=new GetObject()) {
    go.SetCommandPrompt("选择套料实体或切割线，按回车。半径 0 使用原规格");
    go.GeometryFilter=ObjectType.Curve|ObjectType.Brep|ObjectType.Extrusion|ObjectType.Surface;go.SubObjectSelect=false;go.GroupSelect=true;
    go.AddOptionToggle(new Rhino.UI.LocalizeStringPair("R08","四毫米R08"),ref radiusToggle);
    go.AddOptionDouble(new Rhino.UI.LocalizeStringPair("SlotOffset","槽宽补偿"),ref offset);
    go.AddOptionDouble(new Rhino.UI.LocalizeStringPair("Radius","倒圆半径"),ref radius);
    int corner=go.AddOptionList("CornerMode",new[]{"StockRules","InnerRound","Relief"},cornerMode);
    go.EnableClearObjectsOnEntry(false);go.EnableUnselectObjectsOnExit(false);
    while(true) {
     var answer=go.GetMultiple(1,0);
     if(answer==GetResult.Option){if(go.OptionIndex()==corner)cornerMode=go.Option().CurrentListOptionIndex;go.EnablePreSelect(false,true);continue;}
     if(go.CommandResult()!=Result.Success)return go.CommandResult();
     if(answer!=GetResult.Object)return Result.Cancel;break;
    }
    settings=new ProcessingSettings(radiusToggle.CurrentValue,offset.CurrentValue,radius.CurrentValue,cornerMode);
    var ids=new HashSet<Guid>();
    for(int i=0;i<go.ObjectCount;i++)if(ids.Add(go.Object(i).ObjectId)) {
     var obj=go.Object(i).Object();
     if(obj==null)continue;
     if(WoodNest.NestInput.IsAuxiliary(obj)){auxiliary++;continue;}
     selected.Add(obj);
    }
   }}finally{radiusToggle.Dispose();offset.Dispose();radius.Dispose();}
   if(preferences!=null){preferences.SetDouble("SlotOffset",settings.SlotOffsetMm);preferences.SetDouble("Radius",settings.RadiusMm);
    preferences.SetInteger("CornerMode",cornerMode);preferences.SetBool("R08",settings.FourMmR08);}
   if(auxiliary>0)RhinoApp.WriteLine("已略过 {0} 个压痕或板框对象。",auxiliary);
   if(selected.Count==0)return Result.Nothing;
   try{WoodNest.NativeDwgScheme.Apply(doc);}
   catch(Exception e){RhinoApp.WriteLine("原生DWG预设未就绪，未修改刀线："+e.Message);return Result.Failure;}
   string runId=DateTime.Now.ToString("yyyyMMdd_HHmmss_fff",CultureInfo.InvariantCulture);
   var report=new StringBuilder();report.AppendLine("WoodFilletR13 "+Version+" / "+runId);
   report.AppendLine("文档："+doc.Name+"；单位："+doc.ModelUnitSystem+"；绝对公差："+(tol/scale).ToString("G6",CultureInfo.InvariantCulture)+"mm");
   report.AppendLine("本次规格："+settings.Label);RhinoApp.WriteLine("本次规格："+settings.Label);
   var failed=new HashSet<Guid>();var sources=new List<SourceCurve>();
   int changed=0,skipped=0,failures=0,duplicates=0,repaired=0,needsReview=0;bool cancelled=false;
   var reviewSelected=new HashSet<Guid>();
   var generated=new HashSet<Guid>();
   foreach(var obj in selected)if(obj.Geometry is Curve &&
    obj.Attributes.GetUserString("WoodNest.Drawing")=="Make2D" && obj.Attributes.GetUserString("WoodDieNode.GapMm")==null &&
    !WoodNest.NestInput.IsAuxiliary(obj))generated.Add(obj.Id);
   var clock=Stopwatch.StartNew();long lastUpdate=0;int progress=0,total=Math.Max(1,selected.Count);
   EventHandler escape=(sender,e)=>cancelled=true;RhinoApp.EscapeKeyPressed+=escape;
   workPulse=()=>{
    if(clock.ElapsedMilliseconds-lastUpdate>100){lastUpdate=clock.ElapsedMilliseconds;Rhino.UI.StatusBar.UpdateProgressMeter(progress,true);RhinoApp.Wait();}
    if(cancelled)throw new OperationCanceledException();
   };
   Rhino.UI.StatusBar.ShowProgressMeter(0,total,"WoodFillet：整理/识别/检查（Esc停止）",true,true);
   var undo=new WoodNest.CommandUndo(doc,"WoodNest 卡口倒圆");
   try {
    WoodNest.MachiningCurves.PrepareDrawing(doc);
    LockArchive(doc,false);
    var solids=selected.Where(o=>!(o.Geometry is Curve)).ToArray();
    var staged=selected.Where(o=>o.Attributes.GetUserString(WoodNest.MachiningCurves.Stage)!=null).ToArray();
    var owners=new HashSet<string>(staged.Select(o=>o.Attributes.GetUserString(WoodNest.MachiningCurves.Source)));
    var nested=new HashSet<string>(staged.Where(o=>o.Attributes.GetUserString(WoodNest.MachiningCurves.Stage)==WoodNest.MachiningCurves.Nested)
     .Select(o=>o.Attributes.GetUserString(WoodNest.MachiningCurves.PartKey)));
    selected.RemoveAll(o=>!(o.Geometry is Curve));
    foreach(var solid in solids) {
     Pulse();string stage=solid.Attributes.GetUserString(WoodNest.MachiningCurves.Stage);
     if((stage==null && owners.Contains(solid.Id.ToString())) || (stage==WoodNest.MachiningCurves.Flat &&
      nested.Contains(solid.Attributes.GetUserString(WoodNest.MachiningCurves.PartKey))) || WoodNest.BoardSections.HasSection(doc,solid))continue;
     try {
      var ids=WoodNest.BoardSections.Write(doc,solid);
      foreach(var id in ids){generated.Add(id);selected.Add(doc.Objects.FindId(id));}
     }catch(InvalidOperationException error) {
      failures++;failed.Add(solid.Id);var loc=solid.Geometry.GetBoundingBox(true).Center;
      RhinoApp.WriteLine("截面 {0}。{1}",solid.Id,error.Message);
      report.AppendLine("截面 "+solid.Id+"。"+error.Message+" 位置="+loc);
     }
    }
    total=Math.Max(total,selected.Count);
    var pending=new List<RhinoObject>();
    foreach(var obj in selected) {
     Pulse();
     var curve=obj.Geometry as Curve;
     if(!WoodNest.MachiningCurves.IsGeometrySafe(curve,tol)) {
      failures++;failed.Add(obj.Id);
      string issue="轮廓无效、退化或坐标无效，已跳过。";
      var box=curve==null?BoundingBox.Empty:curve.GetBoundingBox(false);
      report.AppendLine(obj.Id+" "+issue+(box.IsValid?" 位置="+box.Center:""));RhinoApp.WriteLine("{0} {1}",obj.Id,issue);continue;
     }
     if(HasCurrentStampForSettings(obj,settings)){skipped++;report.AppendLine("跳过本规格已完成且未修改对象："+obj.Id);continue;}
     if(curve!=null && !curve.IsClosed && obj.Attributes.GetUserString("WoodDieNode.GapMm")!=null) {
      skipped++;report.AppendLine("跳过已打节点的断口线，请选用打节点前的闭合轮廓："+obj.Id);continue;
     }
     if(curve!=null && string.IsNullOrWhiteSpace(obj.Attributes.GetUserString(LocalRolesKey)) && PreserveCircularSlot(curve,obj.Attributes.GetUserString("WF.ResultKind"),obj.Attributes.GetUserString("WF.Rule"),scale,tol)) {
      skipped++;report.AppendLine("跳过已完成的2mm方孔R1圆角结果，保持直径2mm，不按螺丝孔再次缩孔："+obj.Id);continue;
     }
     if(obj.Attributes.GetUserString("WF.ResultId")!=null){skipped++;report.AppendLine("跳过归档源线："+obj.Id);continue;}
     pending.Add(obj);
    }
    sources=InputPipeline.Deduplicate(pending,Math.Min(tol,.000001*scale),Pulse,out duplicates,Math.Min(tol,.002*scale));
    var groups=InputPipeline.Group(sources,tol,Pulse);total=Math.Max(total,groups.Count);
    var closed=sources.Where(source=>source.Error==null && source.Curve.IsClosed)
     .ToDictionary(source=>source.Curve,source=>source.Curve.GetBoundingBox(true));
    var neighbors=new Dictionary<Curve,BoundingBox>(closed);
    if(settings.Relief)foreach(var obj in doc.Objects.GetObjectList(ObjectType.Curve)) {
     if(WoodNest.NestInput.IsAuxiliary(obj))continue;
     var curve=obj.Geometry as Curve;if(curve==null || !curve.IsClosed || !curve.IsValid)continue;
     var bounds=curve.GetBoundingBox(true);
     if(bounds.IsValid && Math.Abs(bounds.Min.Z)<=tol && Math.Abs(bounds.Max.Z)<=tol && !neighbors.ContainsKey(curve))
      neighbors.Add(curve,bounds);
    }
    int number=0;
    foreach(var group in groups) {
     Pulse();number++;progress=Math.Min(number,total);Curve[] joined=null;EngineResult result=null;
     var location=group.Sources[0].Curve.GetBoundingBox(true).Center;
     try {
      if(group.Error!=null)throw new GeometryIssue(group.Error,group.Problems.Count>0?group.Problems[0]:location);
      foreach(var obj in Originals(group))if(obj.IsLocked || obj.IsReference)throw new GeometryIssue("锁定或引用对象不能转换。",location);
      var curves=new List<Curve>();foreach(var source in group.Sources)curves.Add(source.Curve);
      joined=curves.Count==1 && curves[0].IsClosed?new Curve[]{curves[0].DuplicateCurve()}:Curve.JoinCurves(curves,tol);
      if(joined==null || joined.Length!=1 || !joined[0].IsClosed)throw new GeometryIssue("拼接未得到单一闭合轮廓，请检查重复/分叉/断口。",location);
      string cutRole=group.Sources[0].Originals[0].Attributes.GetUserString(WoodNest.MachiningCurves.CutRole);
      bool isHole=cutRole==WoodNest.MachiningCurves.Hole ||
       (cutRole==null && WoodNest.MachiningCurves.InsideOddNumber(joined[0],closed,tol));
      WoodNest.MachiningCurves.Orient(joined[0],isHole);
      string roles=GroupRoles(group);
      result=(settings.Relief && isHole && string.IsNullOrWhiteSpace(roles)?RectangularRelief(doc,joined[0],scale,settings):null)
       ??ProcessWithOptions(doc,joined[0],scale,roles,settings);Pulse();
      if(!string.IsNullOrWhiteSpace(result.Decisions))report.AppendLine("组"+number+" 判定依据：\n"+result.Decisions);
      if(result.Reviews.Count>0) {
       needsReview++;foreach(var review in result.Reviews)report.AppendLine("WQ-"+needsReview.ToString("000")+"："+review.Reason+" 位置="+review.Location);
      }
      if(result.Curve==null) {
       if(result.Reviews.Count==0 && ((result.Completed && string.IsNullOrWhiteSpace(result.Decisions)) || group.Sources.Any(source=>source.Originals.Count>1))) {
        result.Curve=joined[0].DuplicateCurve();
        result.Note="规范化既有卡口/重合线，保留当前尺寸与用途。 "+result.Note;
       }else{CacheUnchangedDecision(doc,group,result,settings);skipped++;if(result.Reviews.Count>0)foreach(var obj in Originals(group))reviewSelected.Add(obj.Id);report.AppendLine("组"+number+" "+result.Note);continue;}
      }
      if(result.Reviews.Count==0 && string.IsNullOrWhiteSpace(result.RemainingRoles)) {
       var nativeOutput=WoodNest.LaserCurves.ForModel(result.Curve,tol,scale);
       result.Curve.Dispose();result.Curve=nativeOutput;
      }
      WoodNest.MachiningCurves.Orient(result.Curve,isHole);
      if(settings.Relief)VerifyClearance(joined[0],result.Curve,neighbors,tol);
      ValidateOutput(result.Curve,scale,tol);Pulse();
      Guid id=CommitResult(doc,group,result.Curve,runId,result.Note,result.Kind,result.Decisions,result.RemainingRoles,result.Reviews.Count>0,settings);changed++;repaired+=group.Repaired;
      if(settings.Relief){var output=(Curve)doc.Objects.FindId(id).Geometry;neighbors[output]=output.GetBoundingBox(true);}
      foreach(var obj in Originals(group))generated.Remove(obj.Id);
      generated.Add(id);
      if(result.Reviews.Count>0)reviewSelected.Add(id);
      report.AppendLine("组"+number+" "+result.Note+" 输出="+id+"；公差内端点整理="+group.Repaired);
      foreach(var obj in Originals(group))report.AppendLine("  源="+obj.Id);
     }catch(OperationCanceledException){throw;}
     catch(Exception e) {
      failures++;var issue=e as GeometryIssue;if(issue!=null)location=issue.Location;
      var points=group.Problems.Count>0?group.Problems:new List<Point3d>{location};
      string line="WF-"+failures.ToString("000")+"："+e.Message+" 位置="+location;
      RhinoApp.WriteLine(line);report.AppendLine(line);
      foreach(var point in points)report.AppendLine("  检查位置="+point);
      foreach(var obj in Originals(group)){failed.Add(obj.Id);report.AppendLine("  源="+obj.Id);}
     }finally{if(result!=null)result.Dispose();if(joined!=null)foreach(var c in joined)c.Dispose();}
    }
   }catch(OperationCanceledException) {cancelled=true;report.AppendLine("已取消余下处理；已完成组保留，可Undo。");}
   catch(Exception e) {report.AppendLine("批处理停止："+e.Message);RhinoApp.WriteLine("批处理停止："+e.Message);}
   finally {
    try {
     workPulse=null;RhinoApp.EscapeKeyPressed-=escape;Rhino.UI.StatusBar.HideProgressMeter();LockArchive(doc,true);
     foreach(var source in sources)source.Dispose();
    } finally { undo.Dispose(); }
    if(failed.Count>0)WoodNest.RejectedParts.Show(doc,failed.Select(id=>doc.Objects.FindId(id)));
    if(generated.Count>0)WoodNest.MachiningCurves.SelectNew(doc,generated);
    else{doc.Objects.UnselectAll();foreach(var id in failed)doc.Objects.Select(id);foreach(var id in reviewSelected)doc.Objects.Select(id);}
    doc.Views.Redraw();
   }
   string summary=string.Format("{0}：成功{1}组，跳过{2}，待确认{7}组，失败{3}组/{4}条源线；重复线{5}，公差内接缝{6}。",cancelled?"已停止":"处理完成",changed,skipped,failures,failed.Count,duplicates,repaired,needsReview);
   report.AppendLine(summary);LastReport=report.ToString();
   RhinoApp.WriteLine(summary);
   RhinoApp.WriteLine("失败和待确认位置可查 WoodFilletReport。局部检查 WoodFilletInspect，指定用途 WoodFilletRole，恢复源线 WoodFilletRestore。");
   return Result.Success;
  }
  static void VerifyClearance(Curve before,Curve after,IDictionary<Curve,BoundingBox> closed,double tol) {
   var box=after.GetBoundingBox(true);box.Union(before.GetBoundingBox(true));box.Inflate(tol);
   foreach(var pair in closed) {
    if(!BoundingBox.Intersection(box,pair.Value).IsValid || InputPipeline.Duplicate(before,pair.Key,tol))continue;
    var old=Curve.PlanarClosedCurveRelationship(before,pair.Key,Plane.WorldXY,tol);
    var next=Curve.PlanarClosedCurveRelationship(after,pair.Key,Plane.WorldXY,tol);
    if(old!=next)throw new GeometryIssue("避空角与邻近刀线或孔发生干涉，保留原轮廓。",after.GetBoundingBox(true).Center);
   }
  }
  internal static Result Restore(RhinoDoc doc) {
   var outputs=new List<RhinoObject>();
   using(var go=new GetObject()) {
    go.SetCommandPrompt("选择要恢复原始源线的加工结果，回车确认");go.GeometryFilter=ObjectType.Curve;go.SubObjectSelect=false;
    go.GetMultiple(1,0);if(go.CommandResult()!=Result.Success)return go.CommandResult();
    for(int i=0;i<go.ObjectCount;i++)outputs.Add(go.Object(i).Object());
   }
   LockArchive(doc,false);int count=0;
   try {
    foreach(var output in outputs) {
     string text=output.Attributes.GetUserString("WF.SourceIds");if(text==null)continue;
     var sources=new List<RhinoObject>();bool ok=true;
     foreach(string value in text.Split(';')){Guid id;var source=Guid.TryParse(value,out id)?doc.Objects.FindId(id):null;if(source==null){ok=false;break;}sources.Add(source);}
     if(!ok){RhinoApp.WriteLine("源线缺失，未删除结果："+output.Id);continue;}
     var backup=new List<ObjectAttributes>();
     try {
      foreach(var source in sources) {
       backup.Add(source.Attributes.Duplicate());Guid layerId;int index=-1;
       if(Guid.TryParse(source.Attributes.GetUserString("WF.OriginalLayer"),out layerId)){var layer=doc.Layers.FindId(layerId);if(layer!=null)index=layer.Index;}
       if(index<0)index=doc.Layers.CurrentLayerIndex;
       using(var attributes=source.Attributes.Duplicate()) {
        attributes.LayerIndex=index;attributes.SetUserString("WF.OriginalLayer",null);attributes.SetUserString("WF.ResultId",null);attributes.SetUserString("WF.Run",null);
        if(!doc.Objects.ModifyAttributes(source.Id,attributes,true))throw new InvalidOperationException("源线恢复失败。");
        var restored=doc.Objects.FindId(source.Id);
        if(restored.IsHidden && !doc.Objects.Show(source.Id,true))throw new InvalidOperationException("源线无法恢复可见状态。");
       }
      }
      if(!doc.Objects.Delete(output.Id,true))throw new InvalidOperationException("无法移除原加工结果。");count++;
     }catch(Exception e){for(int i=0;i<backup.Count;i++){doc.Objects.ModifyAttributes(sources[i].Id,backup[i],true);doc.Objects.Hide(sources[i].Id,true);}RhinoApp.WriteLine(e.Message);}
     finally{foreach(var attributes in backup)attributes.Dispose();}
    }
   }finally{LockArchive(doc,true);doc.Views.Redraw();}
   RhinoApp.WriteLine("已恢复{0}组源线，可Undo。",count);return Result.Success;
  }
 }
 [System.Runtime.InteropServices.Guid("d35179c7-8f0b-483b-9a84-9da045154136")]
 public sealed class WoodFilletReportCommand : Command {
  public override string EnglishName{get{return "WoodFilletReport";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){RhinoApp.WriteLine(WoodFilletCommand.LastReport);return Result.Success;}
 }
 [System.Runtime.InteropServices.Guid("56b96414-9660-44fd-8248-2f8179cd26bd")]
 public sealed class WoodFilletClearCommand : Command {
  public override string EnglishName{get{return "WoodFilletClearDiagnostics";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){WoodFilletCommand.ClearDiagnostics(doc);doc.Views.Redraw();return Result.Success;}
 }
 [System.Runtime.InteropServices.Guid("4cfbfaae-df3f-4980-9709-3a443c1b2afd")]
 public sealed class WoodFilletRestoreCommand : Command {
  public override string EnglishName{get{return "WoodFilletRestore";}}
  protected override Result RunCommand(RhinoDoc doc,RunMode mode){return WoodFilletCommand.Restore(doc);}
 }
}
