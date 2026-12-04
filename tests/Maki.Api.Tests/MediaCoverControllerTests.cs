using Maki.Api.Configuration;
using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Cover art is library data, and the endpoint that serves it derives a filesystem path from a
/// caller-supplied id. Serving that file without resolving the series first would put every cover in
/// the instance one URL away from any account — including one granted a single root folder — and no
/// other test would notice, because the leak is in what the controller *doesn't* do.
/// </summary>
public class MediaCoverControllerTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _configDir;
    private readonly AppPaths _paths;

    public MediaCoverControllerTests()
    {
        _configDir = Path.Combine(Path.GetTempPath(), "maki-mediacover-tests", Guid.NewGuid().ToString("N"));
        _paths = new AppPaths(_configDir);
    }

    [Fact]
    public async Task ServesACoverForASeriesInAGrantedRootFolder()
    {
        var (granted, _, reader) = Seed();

        var result = await Controller(reader).Cover(granted, default);

        Assert.IsType<PhysicalFileResult>(result);
    }

    [Fact]
    public async Task RefusesACoverForASeriesInAFolderTheUserWasNotGranted()
    {
        var (_, ungranted, reader) = Seed();

        var result = await Controller(reader).Cover(ungranted, default);

        // 404 and not 403: a series the caller cannot see must not be confirmed to exist.
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task ServesEveryCoverToAUserWithAllRootFolders()
    {
        var (granted, ungranted, _) = Seed();
        var admin = _db.SeedUser("admin", MakiPermission.Admin, allRootFolders: true);

        Assert.IsType<PhysicalFileResult>(await Controller(admin, allRootFolders: true).Cover(granted, default));
        Assert.IsType<PhysicalFileResult>(await Controller(admin, allRootFolders: true).Cover(ungranted, default));
    }

    [Fact]
    public async Task ServesTheSmallCoverUnderTheSameVisibilityRule()
    {
        var (granted, ungranted, reader) = Seed();
        File.WriteAllBytes(Path.Combine(_paths.MediaCoverDir, granted.ToString(), "cover-sm.jpg"), [0xFF, 0xD8, 0xFF]);

        var controller = Controller(reader);
        var served = Assert.IsType<PhysicalFileResult>(await controller.SmallCover(granted, default));
        Assert.EndsWith("cover-sm.jpg", served.FileName);
        Assert.Equal("private, max-age=31536000, immutable", controller.Response.Headers.CacheControl.ToString());
        Assert.IsType<NotFoundResult>(await Controller(reader).SmallCover(ungranted, default));
    }

    [Fact]
    public async Task ServesWebpWhenClientAcceptsWebpAndFallsBackToJpegOtherwise()
    {
        var (granted, _, reader) = Seed();
        var dir = Path.Combine(_paths.MediaCoverDir, granted.ToString());
        File.WriteAllBytes(Path.Combine(dir, "cover.webp"), [0x52, 0x49, 0x46, 0x46]);
        File.WriteAllBytes(Path.Combine(dir, "cover-sm.webp"), [0x52, 0x49, 0x46, 0x46]);

        var webpController = Controller(reader);
        webpController.Request.Headers.Accept = "image/avif,image/webp,image/*,*/*;q=0.8";
        var fullWebp = Assert.IsType<PhysicalFileResult>(await webpController.Cover(granted, default));
        Assert.EndsWith("cover.webp", fullWebp.FileName);
        Assert.Equal("image/webp", fullWebp.ContentType);
        Assert.Contains("Accept", webpController.Response.Headers.Vary.ToString());

        var smallWebpController = Controller(reader);
        smallWebpController.Request.Headers.Accept = "image/webp";
        var smallWebp = Assert.IsType<PhysicalFileResult>(await smallWebpController.SmallCover(granted, default));
        Assert.EndsWith("cover-sm.webp", smallWebp.FileName);
        Assert.Equal("image/webp", smallWebp.ContentType);

        var jpegController = Controller(reader);
        jpegController.Request.Headers.Accept = "image/jpeg";
        var fullJpeg = Assert.IsType<PhysicalFileResult>(await jpegController.Cover(granted, default));
        Assert.EndsWith("cover.jpg", fullJpeg.FileName);
        Assert.Equal("image/jpeg", fullJpeg.ContentType);
    }

    /// <summary>
    /// Two series in two root folders, a cover file on disk for each, and a reader granted only the
    /// first. <c>SeedSeries</c> creates a root folder per call, so the two are genuinely separate.
    /// </summary>
    private (int Granted, int Ungranted, int Reader) Seed()
    {
        var granted = _db.SeedSeries("Granted");
        var ungranted = _db.SeedSeries("Ungranted");
        var reader = _db.SeedUser("reader", MakiPermission.None, allRootFolders: false);

        using var db = _db.NewContext();
        var grantedFolder = db.Series.Single(s => s.Id == granted).RootFolderId;
        db.UserRootFolders.Add(new UserRootFolder { UserId = reader, RootFolderId = grantedFolder });
        db.SaveChanges();

        WriteCover(granted);
        WriteCover(ungranted);

        return (granted, ungranted, reader);
    }

    private void WriteCover(int seriesId)
    {
        var dir = Path.Combine(_paths.MediaCoverDir, seriesId.ToString());
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "cover.jpg"), [0xFF, 0xD8, 0xFF]);
    }

    private MediaCoverController Controller(int userId, bool allRootFolders = false) =>
        new(_paths, _db.NewContext(userId, allRootFolders),
            new CoverService(null!, _paths, new FakeAppSettings(), NullLogger<CoverService>.Instance), null!, new TestCurrentUser(userId), new TestLocalizer(), null!,
            NullLogger<MediaCoverController>.Instance)
        {
            // The action sets a response header, which needs a real HttpContext behind it.
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_configDir, recursive: true); } catch (IOException) { }
    }
}
