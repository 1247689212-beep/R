using System;
using System.Collections.Generic;
using System.Text;
using Rhino;
using Rhino.Geometry;
namespace WoodFilletR13 {
 public sealed partial class WoodFilletCommand {
  static Curve DecisionPolygon(double[][] xy,double s) {var points=new List<Point3d>();foreach(var p in xy)points.Add(new Point3d(p[0]*s,p[1]*s,0));points.Add(points[0]);return new PolylineCurve(points);}
  static Curve DecisionConflictExample(double s,bool independentTab) {
   var xy=new List<double[]>{new double[]{0,0},new double[]{20,0},new double[]{20,5},new double[]{17,5},new double[]{17,8},new double[]{20,8},new double[]{20,11},new double[]{23,11},new double[]{23,8},new double[]{28,8},new double[]{28,20},new double[]{0,20}};
   if(independentTab)xy.AddRange(new double[][]{new double[]{0,14},new double[]{-2,14},new double[]{-2,10},new double[]{0,10}});
   return DecisionPolygon(xy.ToArray(),s);
  }
  static Curve CloseRecesses(double spacing,double s) {
   return DecisionPolygon(new double[][]{new double[]{0,0},new double[]{20,0},new double[]{20,4},new double[]{17,4},new double[]{17,7},new double[]{20,7},new double[]{20,7+spacing},new double[]{17,7+spacing},new double[]{17,10+spacing},new double[]{20,10+spacing},new double[]{20,20},new double[]{0,20}},s);
  }
  static Curve MixedIntentExample(double s) {
   return DecisionPolygon(new double[][]{new double[]{0,0},new double[]{24,0},new double[]{24,3},new double[]{20,3},new double[]{20,6},new double[]{24,6},new double[]{24,12},new double[]{20,12},new double[]{20,14},new double[]{18,14},new double[]{18,12},new double[]{15,12},new double[]{15,14},new double[]{13,14},new double[]{13,12},new double[]{0,12}},s);
  }
  static Curve MixedCurvedIntentExample(double s) {
   var output=new PolyCurve();
   var linePoints=new Point3d[]{new Point3d(-6*s,-10*s,0),new Point3d(12*s,-10*s,0),new Point3d(12*s,-7*s,0),new Point3d(9*s,-7*s,0),new Point3d(9*s,-4*s,0),new Point3d(12*s,-4*s,0),new Point3d(12*s,-2*s,0),new Point3d(7*s,-2*s,0)};
   for(int i=0;i<linePoints.Length-1;i++)using(var edge=new LineCurve(linePoints[i],linePoints[i+1]))output.Append(edge);
   using(var curve=NurbsCurve.Create(false,3,new Point3d[]{new Point3d(7*s,-2*s,0),new Point3d(6*s,-1.5*s,0),new Point3d(4*s,-.25*s,0),new Point3d(3*s,0,0)}))output.Append(curve);
   var notch=new Point3d[]{new Point3d(3*s,0,0),new Point3d(3*s,-5*s,0),new Point3d(0,-5*s,0),Point3d.Origin};
   for(int i=0;i<notch.Length-1;i++)using(var edge=new LineCurve(notch[i],notch[i+1]))output.Append(edge);
   using(var curve=NurbsCurve.Create(false,3,new Point3d[]{Point3d.Origin,new Point3d(-s,-.25*s,0),new Point3d(-3*s,-1.5*s,0),new Point3d(-4*s,-2*s,0)}))output.Append(curve);
   using(var edge=new LineCurve(new Point3d(-4*s,-2*s,0),new Point3d(-6*s,-2*s,0)))output.Append(edge);
   using(var edge=new LineCurve(new Point3d(-6*s,-2*s,0),linePoints[0]))output.Append(edge);return output;
  }
  static int CountStraight(Curve curve,double length,double tol) {
   var parts=new List<Curve>();int count=0;try{ProfileParts(curve,parts);foreach(var p in parts)if(p.IsLinear(tol) && Math.Abs(p.GetLength()-length)<=tol)count++;return count;}finally{foreach(var p in parts)p.Dispose();}
  }
  static bool HasDecisionEdge(Curve curve,Point3d a,Point3d b,double tol) {
   var parts=new List<Curve>();try {
    ProfileParts(curve,parts);foreach(var p in parts)if(p.IsLinear(tol) && ((p.PointAtStart.DistanceTo(a)<=tol && p.PointAtEnd.DistanceTo(b)<=tol) || (p.PointAtStart.DistanceTo(b)<=tol && p.PointAtEnd.DistanceTo(a)<=tol)))return true;return false;
   }finally{foreach(var p in parts)p.Dispose();}
  }
  static void DecisionRegression(RhinoDoc doc,StringBuilder log,ref int passed,ref int failed) {
   double s=RhinoMath.UnitScale(UnitSystem.Millimeters,doc.ModelUnitSystem),tol=doc.ModelAbsoluteTolerance;
   foreach(double depth in new double[]{2,2.5,3,4})foreach(bool reverse in new bool[]{false,true})foreach(bool nurbs in new bool[]{false,true})foreach(FeatureChoice choice in new FeatureChoice[]{FeatureChoice.Tabs,FeatureChoice.CrossSlot,FeatureChoice.Keep}) {
    string name="同形不同用途 深"+depth+"/"+choice+"/反向"+reverse+"/NURBS"+nurbs;Curve input=TwinTabExample(depth,3,s,false);
    try {
     var candidates=CollectCandidates(doc,input,s);if(candidates.Count!=1)throw new Exception("成对凸台应有一个局部候选。");
     string policy=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=choice,Anchors=candidates[0].Anchors}})+"\r\n \n";
     if(reverse)input.Reverse();if(nurbs){var nc=input.ToNurbsCurve();input.Dispose();input=nc;input.ChangeClosedCurveSeam(input.Domain.ParameterAt(.13));}
     string before=CurveFingerprint(input);
     using(var result=ProcessWithRoles(doc,input,s,policy)) {
      if(result.Reviews.Count!=0)throw new Exception("有效局部标记被误判失效。");
      if(choice==FeatureChoice.Keep){if(result.Curve!=null)throw new Exception("保持标记仍改变了几何。");}
      else {
       if(result.Curve==null)throw new Exception("指定用途没有生成结果。");ValidateOutput(result.Curve,s,tol);
       var rootA=candidates[0].Anchors[1];var rootB=candidates[0].Anchors[2];var across=rootB-rootA;across.Unitize();
       if(choice==FeatureChoice.Tabs && !HasDecisionEdge(result.Curve,rootA,rootB,tol))throw new Exception("凸台根部间距或端点改变。");
       if(choice==FeatureChoice.CrossSlot && !HasDecisionEdge(result.Curve,rootA+across*.1*s,rootB-across*.1*s,tol))throw new Exception("明确指定U槽却未在目标位置按2.8mm生成。");
       using(var repeat=ProcessWithRoles(doc,result.Curve,s,result.RemainingRoles))if(repeat.Curve!=null || repeat.Reviews.Count!=0)throw new Exception("已应用用途重复加工或标记未正确消费。");
      }
      if(string.IsNullOrEmpty(result.Decisions) || !result.Decisions.Contains("用户局部用途"))throw new Exception("缺少局部判定依据。");
     }
     if(before!=CurveFingerprint(input))throw new Exception("输入曲线被改变。");passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}finally{input.Dispose();}
   }
   foreach(bool independent in new bool[]{false,true})foreach(bool reverse in new bool[]{false,true}) {
    string name="重叠候选保留冲突区/独立凸台"+independent+"/反向"+reverse;
    using(var input=DecisionConflictExample(s,independent))try {
     if(reverse)input.Reverse();string before=CurveFingerprint(input);
     using(var result=ProcessGeometry(doc,input,s)) {
      if(result.Reviews.Count!=2)throw new Exception("没有标出两个共享边界的待确认候选。");
      if(independent) {
       if(result.Curve==null)throw new Exception("独立凸台未继续加工。");ValidateOutput(result.Curve,s,tol);
       foreach(var point in new Point3d[]{new Point3d(17*s,5*s,0),new Point3d(17*s,8*s,0),new Point3d(20*s,8*s,0),new Point3d(20*s,11*s,0),new Point3d(23*s,11*s,0)}){double t;if(!result.Curve.ClosestPoint(point,out t) || result.Curve.PointAt(t).DistanceTo(point)>tol)throw new Exception("冲突区被改变。");}
      }else if(result.Curve!=null)throw new Exception("只有冲突区时不应改形。");
     }
     if(before!=CurveFingerprint(input))throw new Exception("冲突时输入改变。");passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(double spacing in new double[]{.3,.8})foreach(bool reverse in new bool[]{false,true}) {
    string name="共用直肩入口空间"+spacing+"/反向"+reverse;
    using(var input=CloseRecesses(spacing,s))try {
     if(reverse)input.Reverse();using(var result=ProcessGeometry(doc,input,s)) {
      if(spacing<.4){if(result.Curve!=null || result.Reviews.Count!=2)throw new Exception("入口切角相撞时没有保留待确认。");}
      else if(result.Curve==null || result.Reviews.Count!=0 || CountStraight(result.Curve,2.8*s,tol)<2)throw new Exception("有足够共用边空间的两槽被误拦截。");
     }passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(bool keepTabs in new bool[]{false,true}) {
    string name="同轮廓局部保持/其他特征正常处理"+keepTabs;
    using(var input=MixedIntentExample(s))try {
     var list=CollectCandidates(doc,input,s);if(list.Count!=2)throw new Exception("混合轮廓候选数量错误。");
     FeatureCandidate target=null;foreach(var c in list)if(c.Twin==keepTabs)target=c;
     string policy=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=FeatureChoice.Keep,Anchors=target.Anchors}});
     using(var result=ProcessWithRoles(doc,input,s,policy)) {
      if(result.Curve==null || result.Reviews.Count!=0)throw new Exception("独立特征没有继续加工。");
      var capA=new Point3d(20*s,3.1*s,0);var capB=new Point3d(20*s,5.9*s,0);
      if(keepTabs?!HasDecisionEdge(result.Curve,capA,capB,tol):!HasDecisionEdge(result.Curve,new Point3d(20*s,3*s,0),new Point3d(20*s,6*s,0),tol))throw new Exception("保持范围或其他U槽加工错误。");
      if(keepTabs && !HasDecisionEdge(result.Curve,new Point3d(18*s,12*s,0),new Point3d(15*s,12*s,0),tol))throw new Exception("局部保持的凸台根部改变。");
      using(var repeat=ProcessWithRoles(doc,result.Curve,s,result.RemainingRoles))if(repeat.Curve!=null || repeat.Reviews.Count!=0)throw new Exception("剩余保持标记未稳定保存。");
     }passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(int invalid in new int[]{0,1,2,3,4}) {
    string name="失效/冲突局部标记"+invalid;
    using(var input=TwinTabExample(2,3,s,false))try {
     var candidate=CollectCandidates(doc,input,s)[0];string value;
     if(invalid==0)value="3;NaN,0,0;0,0,0;0,0,0;0,0,0";
     else if(invalid==1)value=new string('x',65537);
     else if(invalid==2){value=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=FeatureChoice.CrossSlot,Anchors=candidate.Anchors}});input.Translate(new Vector3d(10*s,0,0));}
     else if(invalid==3)value=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=FeatureChoice.Keep,Anchors=candidate.Anchors},new LocalRole{Choice=FeatureChoice.CrossSlot,Anchors=candidate.Anchors}});
     else value="bad metadata";
     using(var result=ProcessWithRoles(doc,input,s,value))if(result.Curve!=null || result.Reviews.Count==0)throw new Exception("失效标记没有保留原线待确认。");
     passed++;log.AppendLine("PASS "+name);
    }catch(Exception e){failed++;log.AppendLine("FAIL "+name+"："+e.Message);}
   }
   foreach(bool reverse in new bool[]{false,true})using(var input=MixedCurvedIntentExample(s))try {
    var candidates=CollectCandidates(doc,input,s);if(candidates.Count!=1)throw new Exception("曲肩混合轮廓的直线候选数量错误。");
    string policy=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=FeatureChoice.Keep,Anchors=candidates[0].Anchors}});if(reverse)input.Reverse();
    using(var result=ProcessWithRoles(doc,input,s,policy)) {
     if(result.Curve==null || result.Reviews.Count!=0 || !HasDecisionEdge(result.Curve,new Point3d(9*s,-7*s,0),new Point3d(9*s,-4*s,0),tol)
      || !HasDecisionEdge(result.Curve,new Point3d(.1*s,-5*s,0),new Point3d(2.9*s,-5*s,0),tol))throw new Exception("曲肩加工改变了局部保持范围，或遗漏应加工曲肩。");
     using(var repeat=ProcessWithRoles(doc,result.Curve,s,result.RemainingRoles))if(repeat.Curve!=null || repeat.Reviews.Count!=0)throw new Exception("曲肩与保持标记组合重复加工。");
    }passed++;log.AppendLine("PASS 曲肩加工与独立局部保持/反向"+reverse);
   }catch(Exception e){failed++;log.AppendLine("FAIL 曲肩局部保持："+e.Message);}
   foreach(bool unknownWidth in new bool[]{false,true})using(var input=unknownWidth?TwinTabExample(2,5,s,false):ShallowRecess(3,4,s))try {
    var candidate=CollectCandidates(doc,input,s)[0];string policy=SerializeRoles(new List<LocalRole>{new LocalRole{Choice=unknownWidth?FeatureChoice.CrossSlot:FeatureChoice.Tabs,Anchors=candidate.Anchors}});
    using(var result=ProcessWithRoles(doc,input,s,policy))if(result.Curve!=null || result.Reviews.Count==0)throw new Exception("显式用途绕过了规格或结构条件。");
    passed++;log.AppendLine("PASS 用途不能绕过"+(unknownWidth?"非规格槽宽":"完整凸台证据"));
   }catch(Exception e){failed++;log.AppendLine("FAIL 显式用途安全边界："+e.Message);}
  }
 }
}
