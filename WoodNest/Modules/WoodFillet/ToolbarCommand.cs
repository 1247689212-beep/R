using System;
using System.IO;
using System.Reflection;
using Rhino;
using Rhino.Commands;

namespace WoodFilletR13 {
 [System.Runtime.InteropServices.Guid("77044516-71e4-4e6c-a95b-79f7fe094aad")]
 public sealed class WoodFilletToolbarCommand : Command {
  public override string EnglishName{get{return "WoodFilletToolbar";}}
  internal static Rhino.UI.ToolbarFile OpenToolbar(bool show) {
   string path=Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),"WoodNest.rui");
   if(!File.Exists(path))throw new FileNotFoundException("请将 WoodNest.rui 与 WoodNest.rhp 放在同一文件夹。",path);
   var file=RhinoApp.ToolbarFiles.FindByPath(path)??RhinoApp.ToolbarFiles.Open(path);
   if(file==null || file.ToolbarCount==0)throw new InvalidOperationException("无法读取 WoodNest 工具栏文件。");
   if(show)for(int i=0;i<file.GroupCount;i++)file.GetGroup(i).Visible=true;
   return file;
  }
  protected override Result RunCommand(RhinoDoc doc,RunMode mode) {
   try{OpenToolbar(true);RhinoApp.WriteLine("木板加工工具栏已打开。卡口倒圆按钮左键加工，右键查看报告。");return Result.Success;}
   catch(Exception e){RhinoApp.WriteLine(e.Message);return Result.Failure;}
  }
 }
}
