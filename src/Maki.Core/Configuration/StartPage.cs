namespace Maki.Core.Configuration;

public static class StartPage {
    public const string Home = "home";
    public const string Library = "library";
    public const string Discover = "discover";
    public const string Default = Home;
    public static readonly string[] All = [Home, Library, Discover];
    public static bool IsValid(string? page) => page is not null && All.Contains(page);
}
