namespace Library.Core;

internal readonly record struct ImportClassification(int VideoCount, int ExecutableCount)
{
    public string Kind => (VideoCount > 0, ExecutableCount > 0) switch
    {
        (true, true) => "mixed",
        (true, false) => "video",
        (false, true) => "game",
        _ => "unknown"
    };

    public static ImportClassification From(IReadOnlyCollection<ArchiveEntry> entries) =>
        // Executable-named archive directories historically count as game indicators.
        new(entries.Count(entry => !entry.Directory && entry.Kind == "video"),
            entries.Count(entry => entry.Kind == "exe"));
}
