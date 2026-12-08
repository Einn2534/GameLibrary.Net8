using System.Security.Cryptography;
using System.Text;

namespace Library.Core;

public static class ArchivePasswords
{
    static readonly byte[] Entropy="GameLibrary.ArchivePassword.v1"u8.ToArray();
    public static void SetDefault(LibrarySettings settings,string password)
    {
        if(password.Length==0){settings.DefaultArchivePasswordProtected="";return;}
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("既定のパスワードの保存にはWindowsが必要です。");
        settings.DefaultArchivePasswordProtected=Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password),Entropy,DataProtectionScope.CurrentUser));
    }
    public static string GetDefault(LibrarySettings settings)
    {
        if(settings.DefaultArchivePasswordProtected.Length==0)return "";
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("既定のパスワードの読み取りにはWindowsが必要です。");
        try{return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(settings.DefaultArchivePasswordProtected),Entropy,DataProtectionScope.CurrentUser));}
        catch(Exception error)when(error is CryptographicException or FormatException)
        {throw new InvalidOperationException("保存済みのデフォルトパスワードを読み込めません。設定で入力し直してください。",error);}
    }
    public static string Resolve(Store store,string password)=>password.Length>0?password:GetDefault(store.GetSettings());
}
