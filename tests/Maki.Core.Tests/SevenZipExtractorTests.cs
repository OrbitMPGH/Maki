using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Maki.Core.Import;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

/// <summary>
/// Skipped where 7-Zip is not available to the tests, unless <c>MAKI_REQUIRE_7ZIP=1</c> (CI
/// fetches the pinned Linux binary and sets that so a missing or broken binary fails instead).
/// </summary>
public sealed class SevenZipFactAttribute : FactAttribute
{
    public SevenZipFactAttribute()
    {
        var tool = SevenZipExtractor.Current;
        if ((tool is null || !tool.SupportsSevenZip) &&
            Environment.GetEnvironmentVariable("MAKI_REQUIRE_7ZIP") != "1")
        {
            Skip = "7-Zip is not installed beside the tests";
        }
    }
}

/// <summary>
/// Like <see cref="SevenZipFactAttribute"/>, requiring RAR5 support as well.
/// </summary>
public sealed class SevenZipRar5FactAttribute : FactAttribute
{
    public SevenZipRar5FactAttribute()
    {
        var tool = SevenZipExtractor.Current;
        if ((tool is null || !tool.SupportsSevenZip || !tool.SupportsRar5) &&
            Environment.GetEnvironmentVariable("MAKI_REQUIRE_7ZIP") != "1")
        {
            Skip = "7-Zip with RAR5 support is not installed beside the tests";
        }
    }
}

public class SevenZipExtractorTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-7zip-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public SevenZipExtractorTests()
    {
        Directory.CreateDirectory(_root);
        // Tiny test fixtures are under the 8 MiB production routing threshold; lower it per test
        // class and restore in Dispose. Individual threshold tests override this explicitly.
        SevenZipExtractor.MinArchiveBytes = 0;
    }

    public void Dispose()
    {
        SevenZipExtractor.ToolOverrideForTests = null;
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;
        SevenZipProcess.OnStartedForTests = null;
        SevenZipExtractor.MinArchiveBytes = SevenZipExtractor.DefaultMinArchiveBytes;
        SevenZipExtractor.ListTimeout = TimeSpan.FromMinutes(1);
        SevenZipExtractor.ExtractTimeout = TimeSpan.FromMinutes(15);

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    // ---- Pure parser & security validation unit tests (run on every host, even without 7z) ----

    [Fact]
    public void ParseSltOutput_reads_files_directories_symlinks_hardlinks_and_encryption()
    {
        var output = """
            Path = sub
            Size = 0
            Attributes = D drwxr-xr-x
            Encrypted = -

            Path = sub\RAWS_サンプル（4）\001.jpg
            Size = 12345
            Attributes = A -rw-r--r--
            Encrypted = -

            Path = sub/evil_unix_link.jpg
            Size = 11
            Attributes = A lrwxrwxrwx
            Encrypted = -

            Path = sub/evil_win_link.jpg
            Size = 0
            Attributes = AL
            Encrypted = -

            Path = sub/explicit_sym.jpg
            Size = 0
            Attributes = A
            Symbolic Link = /etc/passwd

            Path = sub/explicit_hard.jpg
            Size = 0
            Attributes = A
            Hard Link = sub/001.jpg

            Path = secret.jpg
            Size = 100
            Attributes = A
            Encrypted = +
            """;

        var entries = SevenZipExtractor.ParseSltOutput(output);

        Assert.Equal(7, entries.Count);
        Assert.True(entries[0].IsDirectory);
        Assert.False(entries[0].IsLinkOrSpecial);

        Assert.Equal("sub/RAWS_サンプル（4）/001.jpg", entries[1].NormalizedPath);
        Assert.Equal(12345, entries[1].Size);
        Assert.False(entries[1].IsDirectory);
        Assert.False(entries[1].IsLinkOrSpecial);
        Assert.False(entries[1].IsEncrypted);

        Assert.True(entries[2].IsLinkOrSpecial);
        Assert.True(entries[3].IsLinkOrSpecial);
        Assert.True(entries[4].IsLinkOrSpecial);
        Assert.True(entries[5].IsLinkOrSpecial);
        Assert.True(entries[6].IsEncrypted);
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("A", false, false)]
    [InlineData("D", true, false)]
    [InlineData("A -rw-r--r--", false, false)]
    [InlineData("D drwxr-xr-x", true, false)]
    [InlineData("A lrwxrwxrwx", false, true)]
    [InlineData("D lrwxrwxrwx", true, true)]
    [InlineData("AL", false, true)]
    [InlineData("DL", true, true)]
    [InlineData("-rw-r--r--", false, false)]
    [InlineData("lrwxrwxrwx", false, true)]
    [InlineData("A prw-r--r--", false, true)]
    [InlineData("A brw-rw----", false, true)]
    public void ParseAttributes_classifies_windows_and_unix_modes(
        string attr, bool expectedDir, bool expectedLinkOrSpecial)
    {
        var (isDir, isLink) = SevenZipExtractor.ParseAttributes(attr);
        Assert.Equal(expectedDir, isDir);
        Assert.Equal(expectedLinkOrSpecial, isLink);
    }

    [Theory]
    [InlineData("001.jpg", true)]
    [InlineData("Vol 01/Chapter 1/p001.png", true)]
    [InlineData("../escape.jpg", false)]
    [InlineData("a/../../escape.jpg", false)]
    [InlineData("./001.jpg", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:/Windows/win.ini", false)]
    [InlineData("C:evil.jpg", false)]
    [InlineData("a//b.jpg", false)]
    [InlineData("", false)]
    public void IsRelativePathSafe_blocks_traversal_and_rooted_paths(string path, bool expected) =>
        Assert.Equal(expected, SevenZipPathValidator.IsRelativePathSafe(path));

    [Fact]
    public void AreAllArchiveEntriesSafeForNativeExtract_rejects_archives_with_any_symlink_or_traversal()
    {
        var clean = new[]
        {
            new SevenZipExtractor.ArchiveEntry("v01/001.jpg", "v01/001.jpg", 10, false, false, false),
            new SevenZipExtractor.ArchiveEntry("readme.txt", "readme.txt", 5, false, false, false)
        };
        Assert.True(SevenZipPathValidator.AreAllArchiveEntriesSafeForNativeExtract(clean));

        var withDirLink = new[]
        {
            new SevenZipExtractor.ArchiveEntry("v01", "v01", 0, true, true, false),
            new SevenZipExtractor.ArchiveEntry("v01/001.jpg", "v01/001.jpg", 10, false, false, false)
        };
        Assert.False(SevenZipPathValidator.AreAllArchiveEntriesSafeForNativeExtract(withDirLink));

        var withTraversal = new[]
        {
            new SevenZipExtractor.ArchiveEntry("v01/001.jpg", "v01/001.jpg", 10, false, false, false),
            new SevenZipExtractor.ArchiveEntry("../evil.txt", "../evil.txt", 5, false, false, false)
        };
        Assert.False(SevenZipPathValidator.AreAllArchiveEntriesSafeForNativeExtract(withTraversal));
    }

    [Fact]
    public void TryValidateSelectedPaths_catches_listfile_unsafe_os_illegal_long_and_colliding_names()
    {
        var staging = At("stage");

        // Leading/trailing whitespace trimmed by 7-Zip listfile parser
        var leadingSpace = new[] { new SevenZipExtractor.ArchiveEntry(" lead.jpg", " lead.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(leadingSpace, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        var trailingSpace = new[] { new SevenZipExtractor.ArchiveEntry("trail.jpg ", "trail.jpg ", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(trailingSpace, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        // Double quotes parsed as quoting by 7-Zip listfile parser
        var quoted = new[] { new SevenZipExtractor.ArchiveEntry("\"001\".jpg", "\"001\".jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(quoted, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        // Segment over Linux NAME_MAX (255 UTF-8 bytes, e.g. 90 CJK chars = 270 bytes)
        var longUtf8 = new string('漢', 90) + ".jpg";
        var tooLong = new[] { new SevenZipExtractor.ArchiveEntry(longUtf8, longUtf8, 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(tooLong, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        // Windows-illegal colon (e.g., "Title: v01/001.jpg")
        var colon = new[] { new SevenZipExtractor.ArchiveEntry("Title: v01/001.jpg", "Title: v01/001.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(colon, staging, out _, isWindowsOverride: true, isCaseInsensitiveOverride: true));
        Assert.True(SevenZipPathValidator.TryValidateSelectedPaths(colon, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        // Windows reserved device name
        var reserved = new[] { new SevenZipExtractor.ArchiveEntry("sub/CON.jpg", "sub/CON.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(reserved, staging, out _, isWindowsOverride: true, isCaseInsensitiveOverride: true));

        // Trailing dot/space on Windows
        var trailingDot = new[] { new SevenZipExtractor.ArchiveEntry("dir./001.jpg", "dir./001.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(trailingDot, staging, out _, isWindowsOverride: true, isCaseInsensitiveOverride: true));

        // Embedded newline or DEL or replacement char
        var newline = new[] { new SevenZipExtractor.ArchiveEntry("a\nb.jpg", "a\nb.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(newline, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        var replacement = new[] { new SevenZipExtractor.ArchiveEntry("a\uFFFDb.jpg", "a\uFFFDb.jpg", 10, false, false, false) };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(replacement, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));

        // Case-insensitive collision
        var collision = new[]
        {
            new SevenZipExtractor.ArchiveEntry("Page01.jpg", "Page01.jpg", 10, false, false, false),
            new SevenZipExtractor.ArchiveEntry("page01.jpg", "page01.jpg", 10, false, false, false)
        };
        Assert.False(SevenZipPathValidator.TryValidateSelectedPaths(collision, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: true));
        Assert.True(SevenZipPathValidator.TryValidateSelectedPaths(collision, staging, out _, isWindowsOverride: false, isCaseInsensitiveOverride: false));
    }

    [Fact]
    public void ParseInfoOutput_enforces_minimum_version_and_detects_formats()
    {
        var current = """
            7-Zip (z) 26.06 (x64) : Copyright (c) 1999-2026 Igor Pavlov : 2026-11-06

            Formats:
              0 C...F..........c.a.m+..  7z       7z            7 z BC AF ' 1C
              0  ...F..................  Rar      rar r00       R a r ! 1A 07 00
              0  ...F..................  Rar5     rar r00       R a r ! 1A 07 01 00
            Codecs:
              0  ED        21 LZMA2
            """;

        var info = SevenZipExtractor.ParseInfoOutput("/bin/7zzs", bundled: true, current);
        Assert.NotNull(info);
        Assert.True(info.SupportsSevenZip);
        Assert.True(info.SupportsRar);
        Assert.True(info.SupportsRar5);
        Assert.Equal(26, info.MajorVersion);
        Assert.Equal(6, info.MinorVersion);

        // Older versions (e.g., 24.09 or p7zip 16.02) must be rejected.
        var outdated = """
            7-Zip 24.09 (x64) : Copyright (c) 1999-2024 Igor Pavlov

            Formats:
              0 C...F..........c.a.m+..  7z       7z
            Codecs:
            """;
        Assert.Null(SevenZipExtractor.ParseInfoOutput("/usr/bin/7z", bundled: false, outdated));
    }

    [Fact]
    public void IndicatesEncryptionError_ignores_encrypted_or_password_in_archive_filename()
    {
        var path = "/library/bad encrypted password.7z";
        var corruptStderr = "ERROR: /library/bad encrypted password.7z : bad encrypted password.7z\nUnexpected end of archive";
        Assert.False(SevenZipExtractor.IndicatesEncryptionError(corruptStderr, string.Empty, path));

        var realEncrypted = "ERROR: /library/vol1.7z\nCan not open encrypted archive. Wrong password?";
        Assert.True(SevenZipExtractor.IndicatesEncryptionError(realEncrypted, string.Empty, "/library/vol1.7z"));
    }

    [Fact]
    public void SweepStaleWorkspaces_removes_only_old_repack_directories()
    {
        var oldDir = At(".maki-repack-old123");
        var freshDir = At(".maki-repack-fresh123");
        var unrelatedDir = At("Series v01");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(freshDir);
        Directory.CreateDirectory(unrelatedDir);
        File.WriteAllText(Path.Combine(oldDir, "001.jpg"), "stale");
        Directory.SetLastWriteTimeUtc(oldDir, DateTime.UtcNow.AddDays(-2));

        SevenZipExtractor.SweepStaleWorkspaces(_root, TimeSpan.FromDays(1));

        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(freshDir));
        Assert.True(Directory.Exists(unrelatedDir));
    }

    // ---- End-to-end integration tests with real 7-Zip binary ----

    [SevenZipFact]
    public void A_small_archive_only_7zip_can_read_is_listed_and_repacked_by_it()
    {
        // SharpCompress has no ARM64 filter.
        var archive = Build7z("small.cb7", solid: true, password: null, method: "ARM64",
            ("c1/p001.jpg", "page-one"u8.ToArray()), ("c1/p002.jpg", "page-two"u8.ToArray()));
        SevenZipExtractor.MinArchiveBytes = SevenZipExtractor.DefaultMinArchiveBytes;

        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var output = At("out", "small.cbz");
        ComicSourceConverter.Materialize(source, output, useHardlinks: false);

        Assert.Equal(["c1/p001.jpg", "c1/p002.jpg"], CbzReader.PageNames(output));
        using var zip = ZipFile.OpenRead(output);
        using var reader = new StreamReader(zip.GetEntry("c1/p002.jpg")!.Open());
        Assert.Equal("page-two", reader.ReadToEnd());
    }

    [SevenZipFact]
    public void Solid_7z_repacks_identically_to_sharpcompress_and_filters_non_images()
    {
        var archive = Build7z("solid.cb7", solid: true,
            ("RAWS_サンプル（4）/p001.jpg", "page-one"u8.ToArray()),
            ("RAWS_サンプル（4）/p002.png", "page-two"u8.ToArray()),
            ("sub [1] (test)/-dash.jpg", "dash-page"u8.ToArray()),
            ("readme.txt", "ignore me"u8.ToArray()),
            ("__MACOSX/._p001.jpg", [0, 5, 22, 7]));

        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var nativeOut = At("out", "native.cbz");
        var fallbackOut = At("out", "fallback.cbz");

        var nativeCalled = false;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => nativeCalled = true;
        ComicSourceConverter.Materialize(source, nativeOut, useHardlinks: false);
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;
        Assert.True(nativeCalled);

        SevenZipExtractor.ToolOverrideForTests = () => null;
        ComicSourceConverter.Materialize(source, fallbackOut, useHardlinks: false);
        SevenZipExtractor.ToolOverrideForTests = null;

        AssertZipEntriesIdentical(nativeOut, fallbackOut);
        Assert.Equal(
            ["RAWS_サンプル（4）/p001.jpg", "RAWS_サンプル（4）/p002.png", "sub [1] (test)/-dash.jpg"],
            CbzReader.PageNames(nativeOut));
    }

    [SevenZipFact]
    public void Small_7z_under_routing_threshold_stays_in_process()
    {
        SevenZipExtractor.MinArchiveBytes = SevenZipExtractor.DefaultMinArchiveBytes;
        var archive = Build7z("small.7z", solid: true, ("001.jpg", "tiny"u8.ToArray()));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var target = At("out", "small.cbz");

        var nativeCalled = false;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => nativeCalled = true;
        ComicSourceConverter.Materialize(source, target, useHardlinks: false);
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;

        Assert.False(nativeCalled, "Small archives under MinArchiveBytes must stay on managed SharpCompress");
        Assert.Equal(["001.jpg"], CbzReader.PageNames(target));
    }

    [SevenZipFact]
    public void Leading_whitespace_entry_falls_back_cleanly_and_imports_all_pages()
    {
        var archive = Build7z("leadspace.7z", solid: true,
            (" lead.jpg", "leading-space"u8.ToArray()),
            ("002.jpg", "normal"u8.ToArray()));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var target = At("out", "leadspace.cbz");

        var nativeCalled = false;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => nativeCalled = true;
        ComicSourceConverter.Materialize(source, target, useHardlinks: false);
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;

        Assert.False(nativeCalled, "Whitespace-edged entry name must fall back instead of being trimmed by 7z listfile");
        Assert.Equal([" lead.jpg", "002.jpg"], CbzReader.PageNames(target));
    }

    [SevenZipFact]
    public void Sliced_solid_7z_repacks_only_the_requested_volume_without_its_prefix()
    {
        var archive = Build7z("pack.7z", solid: true,
            ("Pack vol 01-02/Series v01/001.jpg", "v1-p1"u8.ToArray()),
            ("Pack vol 01-02/Series v01/002.jpg", "v1-p2"u8.ToArray()),
            ("Pack vol 01-02/Series v02/inner/001.jpg", "v2-p1"u8.ToArray()));

        var parts = ComicSourceScanner.Scan(archive).SelectMany(VolumePackSplitter.Split).ToList();
        Assert.Equal(2, parts.Count);

        var target = At("out", "v02.cbz");
        ComicSourceConverter.Materialize(parts.Single(p => p.Name.EndsWith("v02.cbz")), target, useHardlinks: false);

        using var zip = ZipFile.OpenRead(target);
        var entry = Assert.Single(zip.Entries);
        Assert.Equal("inner/001.jpg", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("v2-p1", reader.ReadToEnd());
    }

    [SevenZipFact]
    public void Nested_7z_inside_7z_extracts_and_repacks_cleanly()
    {
        var inner1 = Build7z("inner/Series c001.cb7", solid: true, ("c001 p001.jpg", "chapter-one"u8.ToArray()));
        var inner2 = Build7z("inner/Series c002.cb7", solid: false, ("c002 p001.jpg", "chapter-two"u8.ToArray()));
        var outer = Build7z("outer/Series v01.7z", solid: true,
            ("Series c001.cb7", File.ReadAllBytes(inner1)),
            ("Series c002.cb7", File.ReadAllBytes(inner2)));

        var sources = ComicSourceScanner.Scan(outer).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(["Series c001.cbz", "Series c002.cbz"], sources.Select(s => s.Name));
        Assert.All(sources, s => Assert.NotNull(s.Entry));

        var target = At("out", sources[0].Name);
        ComicSourceConverter.Materialize(sources[0], target, useHardlinks: false);

        Assert.Equal(["c001 p001.jpg"], CbzReader.PageNames(target));
        using var page = CbzReader.OpenPage(target, "c001 p001.jpg");
        using var reader = new StreamReader(page!);
        Assert.Equal("chapter-one", reader.ReadToEnd());
    }

    [SevenZipFact]
    public void Mislabelled_cbz_containing_7z_is_rebuilt_in_place()
    {
        var path = Build7z("Mislabelled Ch.1.cbz", solid: true, ("001.jpg", "real-page"u8.ToArray()));
        var originalBytes = File.ReadAllBytes(path);

        Assert.True(ComicSourceConverter.RepackMislabelled(path));

        Assert.Equal(ArchiveSignature.Container.Zip, ArchiveSignature.Sniff(path));
        Assert.Equal(["001.jpg"], CbzReader.PageNames(path));
        Assert.Equal(originalBytes, File.ReadAllBytes(At("Mislabelled Ch.1.cb7")));
    }

    [SevenZipRar5Fact]
    public void Stored_rar5_stays_in_process_and_self_test_extraction_passes()
    {
        var tool = SevenZipExtractor.Current!;
        Assert.True(SevenZipExtractor.VerifySelfTestExtraction(tool.ExecutablePath, out var err), err);

        // Stored (-m0) RAR5 archives need no decompression dictionary, so they stream directly
        // through SharpCompress without paying child-process spawn or staging disk overhead.
        var rarPath = BuildRar5("Volume 01.cbr",
            ("Vol 01/001.jpg", "rar5-page-1"u8.ToArray()),
            ("Vol 01/002.webp", "rar5-page-2"u8.ToArray()),
            ("Vol 01/credits.txt", "ignore"u8.ToArray()));

        Assert.Equal(ArchiveSignature.Format.Rar, ArchiveSignature.Detect(rarPath));
        var source = Assert.Single(ComicSourceScanner.Scan(rarPath));
        var target = At("out", "rar5-stored.cbz");

        var nativeCalled = false;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => nativeCalled = true;
        ComicSourceConverter.Materialize(source, target, useHardlinks: false);
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;

        Assert.False(nativeCalled, "Stored (-m0) RAR5 should stream in-process without disk staging");
        Assert.Equal(["Vol 01/001.jpg", "Vol 01/002.webp"], CbzReader.PageNames(target));
    }

    [SevenZipRar5Fact]
    public void Mislabelled_cbz_containing_rar5_is_rebuilt_as_cbz_and_keeps_cbr_aside()
    {
        var rarAsCbz = BuildRar5("Disguised.cbz", ("001.jpg", "rar-inside"u8.ToArray()));
        var originalBytes = File.ReadAllBytes(rarAsCbz);

        Assert.True(ComicSourceConverter.RepackMislabelled(rarAsCbz));

        Assert.Equal(ArchiveSignature.Container.Zip, ArchiveSignature.Sniff(rarAsCbz));
        Assert.Equal(["001.jpg"], CbzReader.PageNames(rarAsCbz));
        Assert.Equal(originalBytes, File.ReadAllBytes(At("Disguised.cbr")));
    }

    [SevenZipRar5Fact]
    public void Rar5_with_case_colliding_names_and_colons_and_traversal_stay_safe()
    {
        var collisionRar = BuildRar5("collision.cbr",
            ("Page01.jpg", "upper"u8.ToArray()),
            ("page01.jpg", "lower"u8.ToArray()));
        var collisionTarget = At("out", "collision.cbz");
        ComicSourceConverter.Materialize(
            new ComicSource("collision.cbz", ComicSourceKind.Repack, collisionRar, new FileInfo(collisionRar).Length, []),
            collisionTarget, useHardlinks: false);
        using (var zip = ZipFile.OpenRead(collisionTarget))
        {
            Assert.Equal(2, zip.Entries.Count);
        }

        var traversalRar = BuildRar5("traversal.cbr",
            ("001.jpg", "safe"u8.ToArray()),
            ("../escape.jpg", "nope"u8.ToArray()));
        var traversalTarget = At("out", "traversal.cbz");
        var nativeCalled = false;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => nativeCalled = true;
        ComicSourceConverter.Materialize(
            new ComicSource("traversal.cbz", ComicSourceKind.Repack, traversalRar, new FileInfo(traversalRar).Length, []),
            traversalTarget, useHardlinks: false);
        SevenZipExtractor.OnNativeExtractEnteredForTests = null;
        Assert.False(nativeCalled);
        Assert.False(File.Exists(At("escape.jpg")));
        Assert.False(File.Exists(At("out", "escape.jpg")));

        var colonRar = BuildRar5("colon.cbr", ("Title: v01/001.jpg", "colon-page"u8.ToArray()));
        var colonTarget = At("out", "colon.cbz");
        ComicSourceConverter.Materialize(
            new ComicSource("colon.cbz", ComicSourceKind.Repack, colonRar, new FileInfo(colonRar).Length, []),
            colonTarget, useHardlinks: false);
        Assert.Equal(["Title: v01/001.jpg"], CbzReader.PageNames(colonTarget));
    }

    [SevenZipFact]
    public void Encrypted_7z_fails_promptly_with_InvalidDataException_instead_of_hanging()
    {
        var archive = Build7z("locked.7z", solid: true, password: "secret", ("001.jpg", "locked"u8.ToArray()));
        var source = new ComicSource("locked.cbz", ComicSourceKind.Repack, archive, new FileInfo(archive).Length, []);
        var target = At("out", "locked.cbz");

        Assert.Throws<InvalidDataException>(() => ComicSourceConverter.Materialize(source, target, useHardlinks: false));
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [SevenZipFact]
    public void Corrupt_7z_with_encrypted_in_filename_is_not_misreported_as_encrypted()
    {
        var path = At("bad encrypted.7z");
        // Valid 7z magic signature followed by truncated garbage
        File.WriteAllBytes(path, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04, 0xFF, 0xFF]);
        var source = new ComicSource("bad encrypted.cbz", ComicSourceKind.Repack, path, 10, []);
        var target = At("out", "bad encrypted.cbz");

        var ex = Assert.ThrowsAny<Exception>(() => ComicSourceConverter.Materialize(source, target, useHardlinks: false));
        Assert.DoesNotContain("is encrypted", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [SevenZipFact]
    public void In_flight_cancellation_kills_child_process_and_leaves_no_partial_file()
    {
        // Build a ~4 MB random solid 7z so extraction takes long enough for cancellation to fire mid-child.
        var rng = new Random(42);
        var blob = new byte[4 * 1024 * 1024];
        rng.NextBytes(blob);
        var archive = Build7z("cancel-inflight.7z", solid: true, ("001.jpg", blob));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var target = At("out", "cancel-inflight.cbz");

        using var cts = new CancellationTokenSource();
        var startedPid = 0;
        var launchCount = 0;
        SevenZipProcess.OnStartedForTests = pid =>
        {
            // First launch is `l -slt`, second launch is `x`; cancel as soon as `x` starts.
            if (Interlocked.Increment(ref launchCount) == 2)
            {
                startedPid = pid;
                cts.Cancel();
            }
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ComicSourceConverter.Materialize(source, target, useHardlinks: false, cts.Token));

        Assert.True(startedPid > 0, "Expected extraction child process to launch before cancellation");
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));

        // Verify the child process is actually gone.
        var stillRunning = false;
        try
        {
            using var p = Process.GetProcessById(startedPid);
            stillRunning = !p.HasExited;
        }
        catch (ArgumentException)
        {
            stillRunning = false;
        }

        Assert.False(stillRunning, "Cancelled 7-Zip child process must not survive cancellation");
    }

    [SevenZipFact]
    public void Extraction_timeout_kills_child_and_throws_TimeoutException()
    {
        var rng = new Random(99);
        var blob = new byte[4 * 1024 * 1024];
        rng.NextBytes(blob);
        var archive = Build7z("timeout.7z", solid: true, ("001.jpg", blob));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var target = At("out", "timeout.cbz");

        SevenZipExtractor.ExtractTimeout = TimeSpan.Zero;

        Assert.Throws<TimeoutException>(() =>
            ComicSourceConverter.Materialize(source, target, useHardlinks: false));
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".partial"));
    }

    [SevenZipFact]
    public void Listing_timeout_falls_back_to_sharpcompress()
    {
        var archive = Build7z("slowlist.7z", solid: true, ("001.jpg", "page-one"u8.ToArray()));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));
        var target = At("out", "slowlist.cbz");
        var extracts = 0;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () => Interlocked.Increment(ref extracts);
        SevenZipExtractor.ListTimeout = TimeSpan.Zero;

        ComicSourceConverter.Materialize(source, target, useHardlinks: false);

        Assert.Equal(0, extracts);
        Assert.Equal(["001.jpg"], CbzReader.PageNames(target));
    }

    [SevenZipFact]
    public void Nested_entry_keeps_its_disk_reservation_until_the_workspace_is_disposed()
    {
        var inner = Build7z("inner/Series c001.cb7", solid: true, ("c001 p001.jpg", new byte[64 * 1024]));
        var outer = Build7z("outer/Series v01.7z", solid: true, ("Series c001.cb7", File.ReadAllBytes(inner)));
        var before = SevenZipStaging.ReservedBytes;

        Assert.True(SevenZipExtractor.TryExtractSingleEntry(
            outer, "Series c001.cb7", At("out", "nested.cbz"), CancellationToken.None, out var workspace));
        Assert.True(SevenZipStaging.ReservedBytes - before >= new FileInfo(inner).Length);

        workspace!.Dispose();
        Assert.Equal(before, SevenZipStaging.ReservedBytes);
        Assert.False(Directory.Exists(workspace.WorkspaceDir));
    }

    [SevenZipFact]
    public void No_more_than_one_native_7zip_extraction_runs_at_once()
    {
        var archive = Build7z("concurrent.7z", solid: true, ("001.jpg", "page"u8.ToArray()));
        var source = Assert.Single(ComicSourceScanner.Scan(archive));

        var running = 0;
        var peak = 0;
        SevenZipExtractor.OnNativeExtractEnteredForTests = () =>
        {
            var now = Interlocked.Increment(ref running);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) &&
                   Interlocked.CompareExchange(ref peak, now, seen) != seen)
            {
            }

            Thread.Sleep(75);
            Interlocked.Decrement(ref running);
        };

        var threads = Enumerable.Range(0, 4).Select(i => new Thread(() =>
            ComicSourceConverter.Materialize(source, At("out", $"c{i}.cbz"), useHardlinks: false))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Equal(SevenZipExtractor.MaxConcurrentNativeExtracts, peak);
    }

    // ---- Test fixture helpers ----

    private string Build7z(string relativePath, bool solid, params (string Name, byte[] Bytes)[] entries) =>
        Build7z(relativePath, solid, password: null, entries);

    private string Build7z(string relativePath, bool solid, string? password, params (string Name, byte[] Bytes)[] entries) =>
        Build7z(relativePath, solid, password, method: null, entries);

    private string Build7z(
        string relativePath, bool solid, string? password, string? method, params (string Name, byte[] Bytes)[] entries)
    {
        var tool = SevenZipExtractor.Current ?? throw new InvalidOperationException("7-Zip tool not available");
        var stage = At("stage-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var (name, bytes) in entries)
            {
                var full = Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
            }

            var outPath = At(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

            var psi = new ProcessStartInfo(tool.ExecutablePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = stage
            };
            psi.ArgumentList.Add("a");
            psi.ArgumentList.Add("-t7z");
            psi.ArgumentList.Add(solid ? "-ms=on" : "-ms=off");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-bd");
            if (method is not null)
            {
                psi.ArgumentList.Add("-m0=" + method);
                psi.ArgumentList.Add("-m1=LZMA2");
            }

            if (password is not null)
            {
                psi.ArgumentList.Add("-p" + password);
                psi.ArgumentList.Add("-mhe=on");
            }

            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(outPath);
            psi.ArgumentList.Add(".");

            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"7z a failed ({process.ExitCode}): {stderr}\n{stdout}");
            }

            return outPath;
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    /// <summary>
    /// Writes a minimal spec-compliant RAR 5.0 archive with stored (uncompressed) entries so both
    /// 7-Zip and SharpCompress can decode real RAR5 archives in tests without committing binaries.
    /// </summary>
    private string BuildRar5(string relativePath, params (string Name, byte[] Bytes)[] entries)
    {
        var outPath = At(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

        using var ms = new MemoryStream();
        ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);

        WriteRar5Block(ms, body =>
        {
            WriteVint(body, 1); // type = main
            WriteVint(body, 0); // header flags
            WriteVint(body, 0); // archive flags
        });

        foreach (var (name, bytes) in entries)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var dataCrc = ComputeCrc32(bytes);
            WriteRar5Block(ms, body =>
            {
                WriteVint(body, 2); // type = file
                WriteVint(body, 0x0002); // flags: data area present
                WriteVint(body, (ulong)bytes.Length); // data size
                WriteVint(body, 0x0004); // file flags: CRC32 present
                WriteVint(body, (ulong)bytes.Length); // unpacked size
                WriteVint(body, 0x20); // attributes: archive
                WriteUInt32Le(body, dataCrc); // data CRC32
                WriteVint(body, 0); // compression info: v0, non-solid, method=store (0)
                WriteVint(body, 0); // host OS: Windows
                WriteVint(body, (ulong)nameBytes.Length);
                body.Write(nameBytes);
            });
            ms.Write(bytes);
        }

        WriteRar5Block(ms, body =>
        {
            WriteVint(body, 5); // type = end of archive
            WriteVint(body, 0); // header flags
            WriteVint(body, 0); // end flags
        });

        File.WriteAllBytes(outPath, ms.ToArray());
        return outPath;
    }

    private static void WriteRar5Block(Stream target, Action<MemoryStream> writeBody)
    {
        using var body = new MemoryStream();
        writeBody(body);
        var bodyBytes = body.ToArray();

        using var sizeAndBody = new MemoryStream();
        WriteVint(sizeAndBody, (ulong)bodyBytes.Length);
        sizeAndBody.Write(bodyBytes);
        var crcPayload = sizeAndBody.ToArray();

        WriteUInt32Le(target, ComputeCrc32(crcPayload));
        target.Write(crcPayload);
    }

    private static void WriteVint(Stream s, ulong value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
            {
                b |= 0x80;
            }

            s.WriteByte(b);
        } while (value != 0);
    }

    private static void WriteUInt32Le(Stream s, uint value)
    {
        s.WriteByte((byte)(value & 0xFF));
        s.WriteByte((byte)((value >> 8) & 0xFF));
        s.WriteByte((byte)((value >> 16) & 0xFF));
        s.WriteByte((byte)((value >> 24) & 0xFF));
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static void AssertZipEntriesIdentical(string pathA, string pathB)
    {
        using var zipA = ZipFile.OpenRead(pathA);
        using var zipB = ZipFile.OpenRead(pathB);

        var entriesA = zipA.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal).ToList();
        var entriesB = zipB.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal).ToList();

        Assert.Equal(entriesA.Count, entriesB.Count);
        for (var i = 0; i < entriesA.Count; i++)
        {
            Assert.Equal(entriesA[i].FullName, entriesB[i].FullName);
            Assert.Equal(entriesA[i].Length, entriesB[i].Length);
            Assert.Equal(entriesA[i].Crc32, entriesB[i].Crc32);
        }
    }
}
