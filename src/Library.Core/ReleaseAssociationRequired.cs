namespace Library.Core;

public sealed class ReleaseAssociationRequiredException(ReleaseRow[] choices,string path,string workId):InvalidOperationException("同じ保管物に複数の版が対応しています。版を選択して再試行してください。既存の配置・セーブ対応は保持しています。")
{
    public ReleaseRow[] Choices {get;}=choices;
    public string InputPath {get;}=path;
    public string WorkId {get;}=workId;
}
