namespace SqlCompanion.History;

/// <summary>What a stored version was written from.</summary>
/// <param name="Title">File name (<c>SQLQuery1.sql</c>).</param>
/// <param name="Path">Full path; for an unsaved SSMS window, its temporary file.</param>
public sealed record HistoryDocument(string Title, string? Path);

/// <summary>One search result: a version, and the tab it belongs to.</summary>
/// <param name="TabId">The tab: one query window from opening to closing (and on, when it is reopened).</param>
/// <param name="VersionId">Pass it to <see cref="HistoryStore.GetText"/>.</param>
/// <param name="Document">File name and path.</param>
/// <param name="Server">Server the window was connected to; null when unknown.</param>
/// <param name="Database">Database the window was connected to; null when unknown.</param>
/// <param name="SavedAt">When this version was last written.</param>
/// <param name="IsClosed">The window is not open in any running host.</param>
/// <param name="Versions">Versions the tab has.</param>
/// <param name="Summary">The first line that says something, shortened.</param>
public sealed record HistoryEntry(
    long TabId,
    long VersionId,
    HistoryDocument Document,
    string? Server,
    string? Database,
    DateTimeOffset SavedAt,
    bool IsClosed,
    int Versions,
    string Summary);

/// <summary>Search results, newest first.</summary>
/// <param name="Entries">At most the requested number.</param>
/// <param name="IsTruncated">There were more.</param>
/// <param name="Problem">Why there are none, when that is not simply "no match".</param>
public sealed record HistoryResults(IReadOnlyList<HistoryEntry> Entries, bool IsTruncated, string? Problem = null);

/// <summary>One stored version of a tab.</summary>
public sealed record HistoryVersion(long VersionId, DateTimeOffset SavedAt, string? Server, string? Database);
