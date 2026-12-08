namespace Library.Core;

public record ImportParentChoice(string Id,string Title,string Kind);
public sealed class ImportAssociationRequiredException(ImportParentChoice[] choices,string path):InvalidOperationException("同じ保管物を複数作品が参照しています。登録先の作品を選択してください。手動の親子関係は保持しています。")
{
    public ImportParentChoice[] Choices {get;}=choices;
    public string InputPath {get;}=path;
}
