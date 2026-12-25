using SqlCompanion.Engine;

namespace SqlCompanion.History;

/// <summary>Why a revision was kept. Stored: do not renumber.</summary>
public enum HistoryEventKind
{
    /// <summary>The query was started; whether it finished is not known.</summary>
    Executed = 1,
    Closed = 2,
    Edited = 3,
}

public enum HistoryOutcome
{
    Kept,

    /// <summary>On purpose: excluded, empty, too large, or history is off. Trying again would not help.</summary>
    Refused,

    /// <summary>The file could not be written just now, such as while another engine holds it. Trying again may help.</summary>
    Failed,
}

/// <param name="Kind">What happened.</param>
/// <param name="WindowId">Identifies the window for as long as it is open.</param>
/// <param name="WindowName">Its title or file name.</param>
/// <param name="Text">The window's whole text.</param>
/// <param name="Connection">Its connection; null when unknown.</param>
public sealed record HistoryCapture(HistoryEventKind Kind, string WindowId, string WindowName, string Text, HistoryConnection? Connection)
{
    /// <summary>For <see cref="HistoryEventKind.Executed"/>: the part that ran; null for all of it.</summary>
    public TextSpan? Selection { get; init; }

    /// <summary>The window had changes that were not saved to a file.</summary>
    public bool IsUnsaved { get; init; }
}

/// <summary>Search terms; all must match, ignoring case. Null means any.</summary>
public sealed record HistoryQuery
{
    public string? Text { get; init; }

    public string? Server { get; init; }

    public string? Database { get; init; }

    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? Until { get; init; }

    /// <summary>Only windows closed with unsaved changes.</summary>
    public bool ClosedUnsavedOnly { get; init; }

    public int Limit { get; init; } = 200;
}

/// <param name="Id">For <see cref="HistoryStore.Get"/> and <see cref="HistoryStore.Delete"/>.</param>
/// <param name="Kind">The latest matching event for this text.</param>
/// <param name="At">When that was.</param>
/// <param name="WindowName">The window it happened in.</param>
/// <param name="Connection">The latest connection known for this text, perhaps from an earlier event; null when there is none.</param>
/// <param name="FirstLine">The first line that is not blank.</param>
/// <param name="IsMasked">Passwords were replaced.</param>
/// <param name="Times">How many matching events have this text.</param>
public sealed record HistoryEntry(
    long Id, HistoryEventKind Kind, DateTimeOffset At, string WindowName, HistoryConnection? Connection, string FirstLine, bool IsMasked, int Times);

/// <summary>A server and database that entries were recorded on.</summary>
public sealed record HistoryPlace(string Server, string Database);

public sealed record HistoryContent(string Text, TextSpan? Selection, bool IsMasked);

/// <param name="OffReason">Why nothing is recorded; null when history is on.</param>
/// <param name="Notice">Something the user should know, such as a file that was set aside.</param>
/// <param name="Entries">Stored events.</param>
/// <param name="Bytes">Their size.</param>
public sealed record HistoryStatus(string? OffReason, string? Notice, int Entries, long Bytes);
