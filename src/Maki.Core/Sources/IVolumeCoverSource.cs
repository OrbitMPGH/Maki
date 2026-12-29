namespace Maki.Core.Sources;

/// <summary>One volume's cover in one edition.</summary>
/// <param name="Volume">As the source writes it: "5", "12.5".</param>
/// <param name="Language">The edition, as the source's language code.</param>
/// <param name="FileName">What <see cref="IVolumeCoverSource.VolumeCoverUrl"/> builds the address from.</param>
public sealed record SourceVolumeCover(string Volume, string Language, string FileName);

/// <summary>A source that keeps a cover for each volume of a series.</summary>
public interface IVolumeCoverSource
{
    Task<IReadOnlyList<SourceVolumeCover>> ListVolumeCoversAsync(string sourceSeriesId, CancellationToken ct = default);

    /// <summary>The address of the 256 px JPEG, or null for a name the source would never give a file.</summary>
    Uri? VolumeCoverUrl(string sourceSeriesId, string fileName);
}
