using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Library.Core;

// Keep each parent open without write/delete sharing while creating a managed file.
// This prevents a checked directory from being replaced or turned into a reparse point.
internal sealed class WindowsDirectoryProtection:IDisposable
{
    readonly List<SafeFileHandle> handles=[];
    public WindowsDirectoryProtection(string file,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("保存先の保護にはWindowsが必要です。");
        try
        {
            var parents=new Stack<string>();for(string? p=Path.GetDirectoryName(Path.GetFullPath(file));p!=null;p=Path.GetDirectoryName(p))parents.Push(p);
            while(parents.TryPop(out string? parent))
            {
                ct.ThrowIfCancellationRequested();Files.RejectLinkAncestors(parent);if(!Directory.Exists(parent))Directory.CreateDirectory(parent);
                var handle=CreateFileW(Files.NativePath(parent),0x80000000,1,IntPtr.Zero,3,0x02000000|0x00200000,IntPtr.Zero);
                if(handle.IsInvalid){int code=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(code,"保存先フォルダーを保護できません。");}handles.Add(handle);
                if(!GetFileInformationByHandle(handle,out var info))throw new Win32Exception(Marshal.GetLastWin32Error());
                if((info.Attributes&0x400)!=0||(info.Attributes&0x10)==0)throw new InvalidDataException("保存先の祖先がリンクまたはフォルダー以外です。");
                Files.RejectLinkAncestors(parent);
            }
        }
        catch{Dispose();throw;}
    }
    public void Dispose(){for(int i=handles.Count-1;i>=0;i--)handles[i].Dispose();handles.Clear();}
    [StructLayout(LayoutKind.Sequential)] struct Info{public uint Attributes,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetFileInformationByHandle(SafeFileHandle file,out Info info);
}
