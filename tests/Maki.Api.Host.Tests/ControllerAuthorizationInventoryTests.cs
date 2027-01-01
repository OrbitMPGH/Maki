using System.Reflection;
using Maki.Api.Auth;
using Maki.Api.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

/// <summary>
/// Pins who can reach every controller action. A mutating action with no permission policy falls
/// back to "any signed-in user", and an action marked anonymous needs no sign-in at all; both are
/// legitimate in places and both are exactly what a forgotten attribute looks like. A new action that
/// lands in either group fails here until someone reads it and adds it to the list below.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class ControllerAuthorizationInventoryTests(ConfigDirCollection.SharedHostFixture shared)
{
    private static readonly string[] ReadVerbs = ["GET", "HEAD", "OPTIONS"];

    private sealed record Action(string Name, string[] Verbs, bool Anonymous, string[] Policies)
    {
        public bool HasPolicy => Policies.Length > 0;
    }

    private static IEnumerable<Action> Actions()
    {
        var controllers = typeof(AccountController).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t));

        foreach (var controller in controllers)
        {
            var classAttributes = controller.GetCustomAttributes(inherit: true);
            foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.DeclaringType == typeof(object) || method.DeclaringType == typeof(ControllerBase)
                    || method.IsDefined(typeof(NonActionAttribute), inherit: true))
                {
                    continue;
                }

                var verbs = method.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>()
                    .SelectMany(a => a.HttpMethods)
                    .ToArray();
                if (verbs.Length == 0)
                {
                    continue;
                }

                var all = classAttributes.Concat(method.GetCustomAttributes(inherit: true)).ToList();
                yield return new Action(
                    $"{controller.Name}.{method.Name}",
                    verbs,
                    all.OfType<AllowAnonymousAttribute>().Any(),
                    all.OfType<AuthorizeAttribute>().Select(a => a.Policy).OfType<string>()
                        .Where(p => p.Length > 0).Distinct().ToArray());
            }
        }
    }

    private static string[] Names(IEnumerable<Action> actions) =>
        actions.Select(a => a.Name).Distinct().Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Every_mutating_action_without_a_permission_policy_is_a_reviewed_self_service_action()
    {
        var found = Names(Actions().Where(a =>
            !a.Anonymous && !a.HasPolicy && a.Verbs.Any(v => !ReadVerbs.Contains(v))));

        Assert.True(found.SequenceEqual(SelfService), Diff(found, SelfService));
    }

    [Fact]
    public void Every_anonymous_action_is_a_reviewed_one()
    {
        var found = Names(Actions().Where(a => a.Anonymous));

        Assert.True(found.SequenceEqual(Anonymous), Diff(found, Anonymous));
    }

    [Fact]
    public void Settings_actions_are_admin_except_the_reviewed_ones()
    {
        var settings = Actions().Where(a => a.Name.StartsWith("SettingsController.")).ToList();

        var notAdmin = settings
            .Where(a => !a.Policies.SequenceEqual([Auth.Policies.Admin]))
            .Select(a => $"{a.Name}={(a.HasPolicy ? string.Join("+", a.Policies) : "none")}")
            .Distinct().Order(StringComparer.Ordinal).ToArray();

        Assert.True(notAdmin.SequenceEqual(SettingsNotAdmin), Diff(notAdmin, SettingsNotAdmin));
    }

    [Fact]
    public void Endpoints_outside_the_controllers_are_the_reviewed_ones()
    {
        var factory = shared.Factory;
        var found = factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() is null)
            .Select(e =>
            {
                var verbs = e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                var access = e.Metadata.GetMetadata<IAllowAnonymous>() is not null
                    ? "anonymous"
                    : e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any() ? "authorize" : "fallback policy";
                return $"{(verbs is null ? "ANY" : string.Join("/", verbs))} {e.RoutePattern.RawText} ({access})";
            })
            .Distinct().Order(StringComparer.Ordinal).ToArray();

        Assert.True(found.SequenceEqual(OtherEndpoints), Diff(found, OtherEndpoints));
    }

    private static string Diff(string[] found, string[] expected) =>
        "Authorization inventory changed. Review each new action and add it to the list if it is meant to be "
        + $"reachable that way.\nNew: [{string.Join(", ", found.Except(expected))}]\n"
        + $"Gone: [{string.Join(", ", expected.Except(found))}]";

    /// <summary>Acts only on the caller's own data, or is gated by a check inside the action.</summary>
    private static readonly string[] SelfService =
    [
        "AccountController.ChangePassword",
        "AccountController.CreateApiKey",
        "AccountController.DisableTwoFactor",
        "AccountController.EnableTwoFactor",
        "AccountController.RegenerateRecoveryCodes",
        "AccountController.RevokeApiKey",
        "AccountController.RevokeSessions",
        "AccountController.SetContentRating",
        "AccountController.SetupTwoFactor",
        "AccountController.UnlinkOidc",
        "AnimeResumeController.Apply",
        "AnimeResumeController.Dismiss",
        "AnimeResumeController.Undismiss",
        "AnimeSignalsController.Settings",
        "AnimeSignalsController.Sync",
        "AuthController.Logout",
        "AuthController.OidcLinkConfirm",
        "CustomRailsController.Count",
        "CustomRailsController.Create",
        "CustomRailsController.Delete",
        "CustomRailsController.Update",
        "DiscoverFiltersController.Create",
        "DiscoverFiltersController.Delete",
        "DiscoverFiltersController.Update",
        "DiscoverWeeklyController.Impressions",
        "HomeController.CatchUpLeft",
        "HomeController.DismissFromAnime",
        "HomeController.HideFromReading",
        "HomeController.RestoreFromAnime",
        "HomeController.UnhideFromReading",
        "HomeReadingHoldController.Hold",
        "HomeReadingHoldController.Undo",
        "InboxController.Clear",
        "InboxController.Dismiss",
        "InboxController.MarkAllRead",
        "InboxController.MarkRead",
        "InboxController.Restore",
        "InboxController.SavePrefs",
        "LibraryFiltersController.Create",
        "LibraryFiltersController.Delete",
        "LibraryFiltersController.Reorder",
        "LibraryFiltersController.Restore",
        "LibraryFiltersController.SetDefault",
        "LibraryFiltersController.Update",
        // Author only, or an admin deleting a shared note; checked in the action, invisible ids 404.
        "NotesController.Create",
        "NotesController.Delete",
        "NotesController.Reply",
        "NotesController.Update",
        "PreviewController.Release",
        "PreviewController.Start",
        "ProgressController.DeleteGoal",
        "ProgressController.SaveGoal",
        "ProgressController.SaveSettings",
        "PushController.SavePrefs",
        "PushController.Subscribe",
        "PushController.Test",
        "PushController.Unsubscribe",
        "ReaderController.CancelEnhance",
        "ReaderController.ChapterVersions",
        "ReaderController.Enhance",
        "ReaderController.MarkRead",
        "ReaderController.MarkUnread",
        "ReaderController.RestoreChaptersState",
        "ReaderController.SaveProgress",
        "ReaderController.SetChaptersState",
        "ReaderController.SetSeriesPageWidth",
        "ReaderController.SetSeriesPrefs",
        "ReaderController.SetSeriesProfile",
        "ReaderController.SetSeriesState",
        "ReaderController.StartKavitaImport",
        "ReaderController.ToggleBookmark",
        "ReaderController.WarmCredits",
        "ReadingProfilesController.Create",
        "ReadingProfilesController.Delete",
        "ReadingProfilesController.Update",
        "RecommendationController.Creator",
        "RecommendationController.DiscoverCohort",
        "RecommendationController.DiscoverCount",
        "RecommendationController.DiscoverFeed",
        "RecommendationController.DiscoverSearch",
        "RecommendationController.Get",
        "RecommendationController.SetDefaults",
        "RecommendationController.SetFollowing",
        "RecommendationController.SetHidden",
        "RecommendationController.SetSearchDefaults",
        "RecommendationFeedbackController.ClearSignalOverride",
        "RecommendationFeedbackController.Mutate",
        "RecommendationFeedbackController.MutateFranchise",
        "RecommendationFeedbackController.SetSignalOverride",
        "RecommendationFeedbackController.Undo",
        "SeriesController.CancelBulk",
        "SeriesController.DismissArchiveHint",
        "SeriesController.DismissCompleteHint",
        "SeriesController.DismissRateHint",
        "SeriesController.DismissRatingCheckpoint",
        "SeriesController.FinalizeRating",
        "SeriesController.SetNotificationMode",
        "SeriesController.SetNotificationModeBulk",
        "SeriesController.SetProvisionalRating",
        "SeriesController.SetRating",
        "SeriesController.SetRatingBreakdown",
        "SeriesController.SetReadingStatus",
        "SeriesController.SetReadingStatusBulk",
        "SeriesRequestsController.Create",
        "SeriesRequestsController.Delete",
        "SeriesRereadController.Start",
        "SeriesRereadController.Stop",
        "SettingsController.SeenAppearanceAnnouncement",
        "SettingsController.SeenLanguageAnnouncement",
        "SettingsController.SeenSourceDiscoveryAnnouncement",
        "SettingsController.SetRatingPrompts",
        "SettingsController.SetRatings",
        "SettingsController.SetReader",
        "SettingsController.SetReadingStatus",
        "SettingsController.SetShortcuts",
        "SettingsController.SetUi",
        "ShortlistController.Acknowledge",
        "ShortlistController.Remove",
        "ShortlistController.Restore",
        "ShortlistController.Save",
        "ShortlistController.UpdateNote",
        "StatsController.RewindPlayed",
        "StatsController.SaveRewindCard",
    ];

    /// <summary>
    /// Sign-in, OIDC and OAuth callbacks, the OPDS feed (its path token authenticates it), the Komga
    /// API (KomgaAuthFilter authenticates every action with the same token, bar two constants), KOReader sync (the
    /// same token, as the username) and the sign-in page's cover mosaic (off unless an admin turns it
    /// on, Safe-rated covers only, blurred on the server).
    /// </summary>
    private static readonly string[] Anonymous =
    [
        "AuthController.Login",
        "AuthController.OidcCallback",
        "AuthController.OidcChallenge",
        "AuthController.Setup",
        "AuthController.TwoFactor",
        "KomgaController.Authors",
        "KomgaController.AuthorsPaged",
        "KomgaController.Book",
        "KomgaController.BookThumbnail",
        "KomgaController.BookThumbnails",
        "KomgaController.Books",
        "KomgaController.BooksList",
        "KomgaController.Claim",
        "KomgaController.ClearBookProgress",
        "KomgaController.Download",
        "KomgaController.EmptyList",
        "KomgaController.Genres",
        "KomgaController.GlobalClientSettings",
        "KomgaController.Languages",
        "KomgaController.LatestBooks",
        "KomgaController.Libraries",
        "KomgaController.Library",
        "KomgaController.MarkSeriesRead",
        "KomgaController.MarkSeriesUnread",
        "KomgaController.Me",
        "KomgaController.NewSeries",
        "KomgaController.NextBook",
        "KomgaController.Nothing",
        "KomgaController.OnDeck",
        "KomgaController.OneSeries",
        "KomgaController.Page",
        "KomgaController.PageThumbnail",
        "KomgaController.Pages",
        "KomgaController.PreviousBook",
        "KomgaController.Publishers",
        "KomgaController.ReleaseDates",
        "KomgaController.Series",
        "KomgaController.SeriesBooks",
        "KomgaController.SeriesList",
        "KomgaController.SeriesThumbnail",
        "KomgaController.SeriesThumbnails",
        "KomgaController.SetBookProgress",
        "KomgaController.SetCookie",
        "KomgaController.SetTachiyomiProgress",
        "KomgaController.SetTachiyomiProgressV2",
        "KomgaController.TachiyomiProgress",
        "KomgaController.TachiyomiProgressV2",
        "KomgaController.Tags",
        "KomgaController.Unsupported",
        "KomgaController.UpdatedSeries",
        "KomgaController.UserClientSettings",
        "KoreaderSyncController.Auth",
        "KoreaderSyncController.Healthcheck",
        "KoreaderSyncController.Pull",
        "KoreaderSyncController.Push",
        "KoreaderSyncController.Register",
        "OpdsController.ChapterCover",
        "OpdsController.Cover",
        "OpdsController.Download",
        "OpdsController.OnDeck",
        "OpdsController.Page",
        "OpdsController.Recent",
        "OpdsController.Root",
        "OpdsController.Search",
        "OpdsController.SearchDescription",
        "OpdsController.SeriesChapters",
        "OpdsController.SeriesList",
        "OpdsController.Thumbnail",
        "ScrobbleController.OAuthCallback",
        "SignInArtController.Mosaic",
    ];

    /// <summary>
    /// Every SettingsController action that is not admin-only, with the policy it has instead. The
    /// per-user settings and the reads the shell needs before it knows whether the caller is an admin.
    /// </summary>
    private static readonly string[] SettingsNotAdmin =
    [
        "SettingsController.GetAnnouncements=none",
        "SettingsController.GetDiscover=none",
        "SettingsController.GetLibrary=none",
        "SettingsController.GetMetadata=none",
        "SettingsController.GetNamingTokens=none",
        "SettingsController.GetOpds=UseOpds",
        "SettingsController.GetRatingPrompts=none",
        "SettingsController.GetRatings=none",
        "SettingsController.GetReader=none",
        "SettingsController.GetReadingStatus=none",
        "SettingsController.GetScrobble=UseTrackers",
        "SettingsController.GetSetup=none",
        "SettingsController.GetShortcuts=none",
        "SettingsController.GetUi=none",
        "SettingsController.RotateOpdsToken=UseOpds",
        "SettingsController.SeenAppearanceAnnouncement=none",
        "SettingsController.SeenLanguageAnnouncement=none",
        "SettingsController.SeenSourceDiscoveryAnnouncement=none",
        "SettingsController.SetDiscover=ChangeContentRating",
        "SettingsController.SetOpds=UseOpds",
        "SettingsController.SetRatingPrompts=none",
        "SettingsController.SetRatings=none",
        "SettingsController.SetReader=none",
        "SettingsController.SetReadingStatus=none",
        "SettingsController.SetScrobble=UseTrackers",
        "SettingsController.SetShortcuts=none",
        "SettingsController.SetUi=none",
    ];

    /// <summary>Everything mapped outside the controllers: the SPA bootstrap, the SPA fallback, the hub and what is left under <c>/komga</c>.</summary>
    private static readonly string[] OtherEndpoints =
    [
        "ANY /komga/{**rest} (anonymous)",
        "ANY /signalr/events (authorize)",
        "ANY /signalr/events/negotiate (authorize)",
        "GET /initialize.json (anonymous)",
        "GET /komga (anonymous)",
        "GET /komga/book/{id:int} (anonymous)",
        "GET /komga/series/{id:int} (anonymous)",
        "GET/HEAD {*path:nonfile} (anonymous)",
    ];
}
