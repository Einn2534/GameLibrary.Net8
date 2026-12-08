namespace Library.Core;

public record WorkRow(string Id, string Title, string Kind, string Description, int MediaCount, int MatchCount, string State, string[] Tags, string CreatedUtc, string UpdatedUtc)
{
 public string MediaSummary=>MatchCount>0?$"{MediaCount}本 · 一致{MatchCount}本":MediaCount.ToString();
 public string PreferredReleaseLabel {get;init;}="";
 public bool PreferredReleaseNeedsReview {get;init;}
}
public record MediaRow(string Id, string WorkId, string Title, string RelativePath, string? Path, string[] Tags, string? Sha256, long Bytes, double? Duration, int? Width, int? Height);
public record ArtifactRow(string Id, string Sha256, long Bytes, string Format, string[] Locations,string InspectionState="known",string? InspectionError=null);
public record ReleaseRow(string Id, string WorkId, string Version, string Platform, string Language, string Edition, string Role);
public record InstallationRow(string Id, string ReleaseId, string ArtifactId, string Root, string? Executable, string State, bool Managed);
public record TagRow(string Id, string Name, int Count);
public record JobRow(string Id, string Kind, string Target, string State, string Phase, string? Error, string UpdatedUtc);
public record WorkDetail(WorkRow Work, MediaRow[] Media, ArtifactRow[] Artifacts, ReleaseRow[] Releases, InstallationRow[] Installations);
public record ImportResult(string WorkId, string ArtifactId, int MediaCount, bool Reused, string Kind);
public record ArchiveEntry(string Path, long Bytes, bool Directory, string Kind);
public record SearchRequest(string Text = "", string Kind = "", string State = "", string Sort = "title", int Page = 0, int PageSize = 60, string[]? Tags = null, string TagMode = "and", string[]? ExcludeTags = null);
public record SearchResult(WorkRow[] Items, int Total);
public record MediaBrowseRow(string Id,string WorkId,string WorkTitle,string Title,string RelativePath,string State,string[] Tags,long Bytes,double? Duration,int? Width,int? Height,string? ProbeError);
public record MediaSearchResult(MediaBrowseRow[] Items,int Total);
public record PresenceResult(string WorkId,string State,string CheckedUtc,string? Error,int AvailableMedia,int TotalMedia);
public sealed class LibrarySettings
{
 public string DataRoot { get; set; } = "";
 public string ExpandedRoot { get; set; } = "";
 public string ArchiveRoot { get; set; } = "";
 public string SevenZip { get; set; } = "";
 public string Ffprobe { get; set; } = "";
 public string Ffmpeg { get; set; } = "";
 public string Player { get; set; } = "";
 public string Language { get; set; } = "ja";
 public string DefaultArchivePasswordProtected { get; set; } = "";
 public int VolumePercent { get; set; } = 20;
 public bool AutoOrganize { get; set; } = false;
 public bool AutoDeleteOld { get; set; } = false;
 public long MaxExpandedBytes { get; set; } = 107374182400;
 public long MaxEntryBytes { get; set; } = 17179869184;
 public int MaxFiles { get; set; } = 50000;
}
