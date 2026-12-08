using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Library.Core;

internal static class WindowsFileRename
{
    // The non-shared source handle keeps its parent chain in place during a same-directory rename.
    internal static void Move(string source,string destination,Action releaseParents)
    {
        using var handle=CreateFileW(Files.NativePath(source),0x00010000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
        releaseParents();
        string name=Files.NativePath(destination);
        int rootOffset=IntPtr.Size, lengthOffset=rootOffset+IntPtr.Size, nameOffset=lengthOffset+4;
        int size=nameOffset+(name.Length+1)*2;IntPtr buffer=Marshal.AllocHGlobal(size);
        try
        {
            for(int i=0;i<size;i++)Marshal.WriteByte(buffer,i,0);
            Marshal.WriteInt32(buffer,lengthOffset,name.Length*2);
            Marshal.Copy(name.ToCharArray(),0,IntPtr.Add(buffer,nameOffset),name.Length);
            if(!SetFileInformationByHandle(handle,3,buffer,(uint)size))throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally{Marshal.FreeHGlobal(buffer);}
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool SetFileInformationByHandle(SafeFileHandle file,int informationClass,IntPtr information,uint size);
}
