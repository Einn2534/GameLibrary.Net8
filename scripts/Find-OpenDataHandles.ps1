param([Parameter(Mandatory=$true)][string]$Root)
$ErrorActionPreference='Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Text;
public static class OpenDataHandles {
 [StructLayout(LayoutKind.Sequential)] struct Entry { public IntPtr Object; public UIntPtr Pid,Handle; public uint Access; public ushort Backtrace,Type; public uint Attributes,Reserved; }
 [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int type,IntPtr buffer,int size,out int needed);
 [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
 [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
 [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr process,UIntPtr handle,IntPtr target,out IntPtr copy,uint access,bool inherit,uint options);
 [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
 [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint GetFinalPathNameByHandle(IntPtr handle,StringBuilder path,uint size,uint flags);
 [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr handle,int info,IntPtr buffer,int size,out int needed);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint QueryDosDevice(string name,StringBuilder target,int size);
 public static string[] Find(int[] ids,string root) {
  var selected=new HashSet<int>(ids); var processes=new Dictionary<int,IntPtr>(); var result=new List<string>(); int size=1048576,needed; IntPtr buffer=IntPtr.Zero;
  var device=new StringBuilder(32768); QueryDosDevice(root.Substring(0,2),device,device.Capacity); string deviceRoot=device.ToString();
  try {
   while(true) { buffer=Marshal.AllocHGlobal(size); int code=NtQuerySystemInformation(64,buffer,size,out needed); if(code==0)break; Marshal.FreeHGlobal(buffer); buffer=IntPtr.Zero; if(code!=unchecked((int)0xC0000004))throw new Exception("Handle query: "+code); size=Math.Max(size*2,needed+65536); }
   long count=Marshal.ReadInt64(buffer); int width=Marshal.SizeOf(typeof(Entry));
   for(long i=0;i<count;i++) {
    var entry=(Entry)Marshal.PtrToStructure(IntPtr.Add(buffer,checked(16+(int)i*width)),typeof(Entry)); int pid=unchecked((int)entry.Pid.ToUInt64()); if(!selected.Contains(pid))continue;
    IntPtr process; if(!processes.TryGetValue(pid,out process)){process=OpenProcess(0x40,false,pid);processes[pid]=process;} if(process==IntPtr.Zero)continue;
    IntPtr copy; if(!DuplicateHandle(process,entry.Handle,GetCurrentProcess(),out copy,0,false,2))continue;
    try { if(GetFileType(copy)!=1)continue; var path=new StringBuilder(32768); uint length=GetFinalPathNameByHandle(copy,path,(uint)path.Capacity,0); string value=path.ToString();
     if(length==0||length>=path.Capacity) {IntPtr nameBuffer=Marshal.AllocHGlobal(65536);try{int nameSize;if(NtQueryObject(copy,1,nameBuffer,65536,out nameSize)!=0)continue;int chars=(ushort)Marshal.ReadInt16(nameBuffer)/2;IntPtr name=Marshal.ReadIntPtr(nameBuffer,8);value=Marshal.PtrToStringUni(name,chars);if(value.StartsWith(deviceRoot,StringComparison.OrdinalIgnoreCase))value=root.Substring(0,2)+value.Substring(deviceRoot.Length);}finally{Marshal.FreeHGlobal(nameBuffer);}}
     if(value.StartsWith("\\\\?\\"))value=value.Substring(4); if(value.Equals(root,StringComparison.OrdinalIgnoreCase)||value.StartsWith(root+"\\",StringComparison.OrdinalIgnoreCase))result.Add(pid+"\t"+value);
    } finally { CloseHandle(copy); }
   }
   return result.ToArray();
  } finally { foreach(var process in processes.Values)if(process!=IntPtr.Zero)CloseHandle(process); if(buffer!=IntPtr.Zero)Marshal.FreeHGlobal(buffer); }
 }
}
'@
$taskProcesses=@(Get-CimInstance Win32_Process)
$taskNames=@{}; foreach($taskProcess in $taskProcesses){$taskNames[[int]$taskProcess.ProcessId]=$taskProcess.Name}
$taskIds=[int[]]@($taskProcesses | ForEach-Object {[int]$_.ProcessId})
foreach($taskHandle in [OpenDataHandles]::Find($taskIds,[IO.Path]::GetFullPath($Root).TrimEnd('\'))){
 $taskParts=$taskHandle.Split("`t",2)
 [pscustomobject]@{ProcessId=[int]$taskParts[0];ProcessName=$taskNames[[int]$taskParts[0]];Path=$taskParts[1]}
}
