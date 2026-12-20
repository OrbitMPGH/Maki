namespace Maki.Sources.GigaViewer;

public record GigaViewerSite(string Name, string DisplayName, string BaseUrl);

public static class GigaViewerSites {
    public static readonly GigaViewerSite ShonenJumpPlus = new("shonenjumpplus", "Shonen Jump+", "https://shonenjumpplus.com");
    public static readonly GigaViewerSite ComicDays = new("comicdays", "Comic Days", "https://comic-days.com");
    public static readonly GigaViewerSite SundayWebry = new("sundaywebry", "Sunday Webry", "https://www.sunday-webry.com");
    public static readonly GigaViewerSite Magcomi = new("magcomi", "MAGCOMI", "https://magcomi.com");
    public static readonly GigaViewerSite TonarinoYj = new("tonarinoyj", "Tonari no Young Jump", "https://tonarinoyj.jp");
    public static readonly GigaViewerSite ComicZenon = new("comiczenon", "Comic Zenon", "https://comic-zenon.com");
    public static readonly GigaViewerSite KurageBunch = new("kuragebunch", "Kurage Bunch", "https://kuragebunch.com");
    public static readonly IReadOnlyList<GigaViewerSite> All =
        [ShonenJumpPlus, ComicDays, SundayWebry, Magcomi, TonarinoYj, ComicZenon, KurageBunch];
}
