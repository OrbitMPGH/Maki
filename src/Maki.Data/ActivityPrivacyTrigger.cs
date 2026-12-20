namespace Maki.Data;

public static class ActivityPrivacyTrigger {
    public const string Create = """
        CREATE TRIGGER TR_Series_PreserveActivityPrivacy
        BEFORE DELETE ON Series
        BEGIN
            UPDATE StatsEvents SET HiddenAfterRemoval = (OLD.Incognito = 2) WHERE SeriesId = OLD.Id;
            UPDATE ReadingSessions SET HiddenAfterRemoval = (OLD.Incognito = 2) WHERE SeriesId = OLD.Id;
        END;
        """;
    public const string Drop = "DROP TRIGGER IF EXISTS TR_Series_PreserveActivityPrivacy;";
}
