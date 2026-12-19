namespace Maki.Core.Scrobbling;

public record ScrobbleTrackerOptions(
    string AniListApiUrl = "https://graphql.anilist.co",
    string AniListOAuthUrl = "https://anilist.co/api/v2/oauth",
    string MalApiUrl = "https://api.myanimelist.net/v2",
    string MalOAuthUrl = "https://myanimelist.net/v1/oauth2",
    string MangaBakaApiUrl = "https://api.mangabaka.org",
    string KitsuApiUrl = "https://kitsu.app/api/edge",
    string KitsuOAuthUrl = "https://kitsu.app/api/oauth",
    string MangaUpdatesApiUrl = "https://api.mangaupdates.com/v1");
