namespace Maki.Core.Sources;

public interface IPageClientSource {
    string PageHttpClientName { get; }
    bool IsPageUrlAllowed(Uri url);
}
