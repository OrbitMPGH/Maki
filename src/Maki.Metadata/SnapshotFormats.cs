namespace Maki.Metadata;

/// <summary>
/// What the snapshots that outlive an update are keyed on in place of
/// <see cref="SnapshotFile.BuildIdentity"/>. Rebuilding these three reads most of the dump, and an
/// update is when most servers restart.
/// <para>
/// Raise a snapshot's number when the same dump and vectors would give other bytes: another layout, or
/// another rule for a value in it (a filter, a parser, a text normalisation, a rounding). The tests in
/// <c>SnapshotFormatTests</c> and <c>VectorIndexBuildParityTests</c> pin the bytes next to the number.
/// They cannot cover every rule, so raise it too for a change they do not notice.
/// </para>
/// </summary>
internal static class SnapshotFormats
{
    public const string Vectors = "vectors-1";
    public const string Catalogue = "catalogue-1";
    public const string Standings = "standings-1";
    public const string Rails = "rails-1";
}
