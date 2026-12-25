namespace Maki.Core.Sources;

/// <summary>A source that declares <see cref="SourceCapabilities.NeedsLogin"/> and can say whether its login is saved.</summary>
public interface ILoginSource
{
    Task<bool> HasLoginAsync(CancellationToken ct = default);
}
