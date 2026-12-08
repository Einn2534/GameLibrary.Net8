using Microsoft.Win32.SafeHandles;
using Microsoft.Data.Sqlite;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Library.Core;

// Directory identity is only a continuity anchor. Content proof is required separately.
internal static class FolderIdentity
{
    public static string Key(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windowsのフォルダー識別が必要です。");
        string native=Files.NativePath(path);
        using var handle = CreateFileW(native, 0, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 18, out var info, (uint)Marshal.SizeOf<FileId>()) || !GetFileInformationByHandle(handle, out var basic)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((basic.Attributes & 0x400) != 0) throw new InvalidDataException("リンクのフォルダーは登録できません。");
        return $"{info.Volume:X16}:{info.Low:X16}{info.High:X16}:{basic.CreatedHigh:X8}{basic.CreatedLow:X8}";
    }
    public static string[] Mutable(SqliteConnection c, SqliteTransaction t, string bindingPaths, string? installation)
    {
        var paths = JsonSerializer.Deserialize<string[]>(bindingPaths) ?? throw new InvalidDataException("可変領域の記録が不正です。");
        if (installation != null)
            paths = paths.Concat(Store.Read(c, "SELECT relativePaths FROM SaveProfile WHERE installationId=$id", r => JsonSerializer.Deserialize<string[]>(r.GetString(0))!, t, ("$id", installation)).SelectMany(p => p)).ToArray();
        return paths.Select(Files.SafeRelative).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    static bool MutableFile(string name, string[] paths) => paths.Any(p => name.Equals(p, StringComparison.OrdinalIgnoreCase) || name.StartsWith(p.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
    public static bool Compatible(FileProof[] prior, FileProof[] current, string kind, string[] mutable)
    {
        var old = prior.Where(f => !MutableFile(f.Path, mutable)).ToArray();
        var next = current.Where(f => !MutableFile(f.Path, mutable)).ToArray();
        if (old.Length == 0) return false;
        if (kind != "video") return Equal(old, next);
        // A video collection can acquire attachments and new clips. Its existing video bytes
        // and every old non-video attachment must still be present; names alone are insufficient.
        var matches = Match(old, next);
        return old.All(f => matches.Any(m => m.Value.Equals(f.Path, StringComparison.OrdinalIgnoreCase) && (Files.Kind(f.Path)=="video" || m.Key.Equals(f.Path,StringComparison.OrdinalIgnoreCase))));
    }
    public static Dictionary<string,string> Match(FileProof[] prior, FileProof[] current)
    {
        var old=prior.ToList();var next=current.ToList();var map=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        bool Same(FileProof a,FileProof b)=>a.Bytes==b.Bytes&&a.Sha256==b.Sha256;
        void Pair(FileProof a,FileProof b){map.Add(b.Path,a.Path);old.Remove(a);next.Remove(b);}
        // Reserve every exact match first; renaming one duplicate must not consume another.
        foreach(var a in old.ToArray()){var b=next.SingleOrDefault(b=>b.Path.Equals(a.Path,StringComparison.OrdinalIgnoreCase)&&Same(a,b));if(b!=null)Pair(a,b);}
        foreach(var a in old.ToArray())
        {
            if(a.NativeId==null)continue;var matches=next.Where(b=>b.NativeId==a.NativeId&&Same(a,b)).ToArray();
            if(matches.Length==1&&old.Count(o=>o.NativeId==a.NativeId&&Same(o,a))==1)Pair(a,matches[0]);
        }
        foreach(var a in old.ToArray())
        {
            var matches=next.Where(b=>Files.Kind(b.Path)=="video"&&Same(a,b)).ToArray();
            if(Files.Kind(a.Path)=="video"&&matches.Length==1&&old.Count(o=>Files.Kind(o.Path)=="video"&&Same(o,a))==1)Pair(a,matches[0]);
        }
        return map;
    }
    static bool Equal(FileProof[] a, FileProof[] b) => a.Length == b.Length && a.All(f => b.Any(n => n.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase) && n.Bytes == f.Bytes && n.Sha256 == f.Sha256));
    [StructLayout(LayoutKind.Sequential)] struct FileId { public ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)] struct BasicInfo { public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileId info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetFileInformationByHandle(SafeFileHandle file, out BasicInfo info);
}
