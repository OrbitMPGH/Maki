using Maki.Core.Entities;

namespace Maki.Api.Services;

/// <summary>
/// One chapter a bulk read-state change touched, with what its progress row held before, so the change
/// can be undone.
/// </summary>
/// <param name="MarkedAt">
/// The <see cref="ChapterProgress.UpdatedAt"/> the change wrote. A row that carries another one was
/// written since, and an undo leaves it alone.
/// </param>
/// <param name="Row">Null where the chapter had no row.</param>
public record ReadMark(int ChapterId, DateTime MarkedAt, ReadMark.State? Row)
{
    /// <summary>Every field a bulk change writes. Reading time is not among them and never moves.</summary>
    public record State(
        int PageIndex,
        double PageOffset,
        int PageCount,
        bool Completed,
        bool External,
        bool Watched,
        bool BulkMarked,
        DateTime? CompletedAt,
        DateTime? UnreadAt,
        DateTime UpdatedAt);

    /// <summary>Call before the row is changed.</summary>
    public static ReadMark Of(int chapterId, DateTime markedAt, ChapterProgress? row) =>
        new(chapterId, markedAt, row is null
            ? null
            : new State(row.PageIndex, row.PageOffset, row.PageCount, row.Completed, row.External, row.Watched,
                row.BulkMarked, row.CompletedAt, row.UnreadAt, row.UpdatedAt));
}
