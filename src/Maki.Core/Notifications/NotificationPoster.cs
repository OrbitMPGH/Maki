namespace Maki.Core.Notifications;

public static class NotificationPoster
{
    public const string FileName = "poster.jpg";
    public const string ContentType = "image/jpeg";

    public static byte[]? Read(INotificationCoverStore? covers, NotificationMessage message)
    {
        if (covers is null || message.SeriesId is not { } seriesId) return null;
        try
        {
            return covers.PosterPathFor(seriesId) is { } path ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
