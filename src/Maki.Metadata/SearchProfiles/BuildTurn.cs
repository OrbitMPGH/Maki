namespace Maki.Metadata.SearchProfiles;

/// <summary>The turn of a build nobody else has to be kept apart from, as in the distribution tools.</summary>
internal sealed class BuildTurn : IDisposable
{
    public static readonly BuildTurn Free = new();

    public void Dispose()
    {
    }
}
