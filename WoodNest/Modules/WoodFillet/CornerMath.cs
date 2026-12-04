using System;

namespace WoodFilletR13 {
 // Geometry-independent solver, exercised by the local C# regression runner.
 internal struct FPoint {
  public double X,Y;
  public FPoint(double x,double y){X=x;Y=y;}
  public static FPoint operator +(FPoint a,FPoint b){return new FPoint(a.X+b.X,a.Y+b.Y);}
  public static FPoint operator -(FPoint a,FPoint b){return new FPoint(a.X-b.X,a.Y-b.Y);}
  public static FPoint operator *(FPoint a,double b){return new FPoint(a.X*b,a.Y*b);}
  public double Length {get{return Math.Sqrt(X*X+Y*Y);}}
  public FPoint Unit(){double n=Length;if(n<1e-15)throw new InvalidOperationException("端部切向量无效。");return this*(1/n);}
  public FPoint Normal(){return new FPoint(-Y,X);}
  public double Dot(FPoint b){return X*b.X+Y*b.Y;}
  public double Cross(FPoint b){return X*b.Y-Y*b.X;}
 }
 internal sealed class CornerSolution {
  public double CurveFraction,CapDistance,Residual;
  public FPoint CurvePoint,CapPoint,Center;
 }
 internal static class CornerMath {
  // point/tangent are parameterized away from the shared corner.
  public static CornerSolution Solve(Func<double,FPoint> point,Func<double,FPoint> tangent,
    FPoint corner,FPoint capOther,double radius,double tolerance) {
   var cap=(capOther-corner).Unit();double capLength=(capOther-corner).Length;
   var initial=tangent(0).Unit();double cross=initial.Cross(cap);
   if(Math.Abs(cross)<0.15)throw new InvalidOperationException("封口与侧边近乎平行，无法确定端部圆角。");
   double sideSign=Math.Sign(cross),lineSign=-sideSign;
   var lineNormal=cap.Normal();
   Func<double,FPoint> center=t=>point(t)+tangent(t).Unit().Normal()*(sideSign*radius);
   Func<double,double> f=t=>(center(t)-corner).Dot(lineNormal)-lineSign*radius;
   CornerSolution best=null;double bestScore=double.MaxValue;
   double lastT=0,lastF=f(0),eps=Math.Min(tolerance*0.02,radius*1e-7);
   for(int step=1;step<=128;step++) {
    double t=step/128.0,value=f(t);
    if(lastF*value<=0 || Math.Abs(value)<eps) {
     double lo=lastT,hi=t,fl=lastF;
     for(int k=0;k<64;k++) {
      double mid=(lo+hi)/2,fm=f(mid);
      if(fl*fm<=0)hi=mid;else{lo=mid;fl=fm;}
     }
     double root=(lo+hi)/2;var c=center(root);var p=point(root);
     double along=(c-corner).Dot(cap);var foot=corner+cap*along;
     double score=(p-corner).Length+along;
     double residual=Math.Abs((c-foot).Length-radius);
     if(along>tolerance && along<capLength-tolerance && (p-corner).Length>tolerance
      && (p-corner).Length<4*radius && along<4*radius && residual<Math.Max(eps*10,tolerance*0.02)
      && score<bestScore) {
      best=new CornerSolution{CurveFraction=root,CapDistance=along,CurvePoint=p,CapPoint=foot,Center=c,Residual=residual};bestScore=score;
     }
    }
    lastT=t;lastF=value;
   }
   if(best==null)throw new InvalidOperationException("R0.9端部无有效相切解，或封口空间不足。");
   return best;
  }
 }
}
