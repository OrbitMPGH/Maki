namespace Maki.Sources.GigaViewer;

public sealed class ShonenJumpPlusSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.ShonenJumpPlus);

public sealed class ComicDaysSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.ComicDays);

public sealed class SundayWebrySource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.SundayWebry);

public sealed class MagcomiSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.Magcomi);

public sealed class TonarinoYjSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.TonarinoYj);

public sealed class ComicZenonSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.ComicZenon);

public sealed class KurageBunchSource(IHttpClientFactory httpClientFactory)
    : GigaViewerSource(httpClientFactory, GigaViewerSites.KurageBunch);
