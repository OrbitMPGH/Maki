using System.Text.RegularExpressions;
using Maki.Core.Entities;

namespace Maki.Core.Tests;

/// <summary>
/// Source rules that used to be prose only (the notes are in docs/agent-notes). Each scans the checked-out source, so a
/// failure names the file and the incident the rule guards.
/// </summary>
public partial class SourceConventionTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Maki.sln")) || File.Exists(Path.Combine(dir.FullName, "Maki.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }

    private static readonly Lazy<IReadOnlyList<(string Path, string Text, string Stripped)>> AllSrcCs = new(() =>
    {
        var files = Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToArray();
        var results = new (string Path, string Text, string Stripped)[files.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
        Parallel.For(0, files.Length, parallel, i =>
        {
            var p = files[i];
            var text = File.ReadAllText(p);
            results[i] = (Path.GetRelativePath(Root, p).Replace('\\', '/'), text, StripComments(text));
        });
        return results;
    });

    private static IEnumerable<(string Path, string Text)> Sources(string glob = "*.cs", string under = "src")
    {
        if (under == "src" && glob.EndsWith(".cs", StringComparison.Ordinal))
        {
            if (glob == "*.cs")
            {
                return AllSrcCs.Value.Select(s => (s.Path, s.Stripped));
            }

            return AllSrcCs.Value
                .Where(s => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(glob, Path.GetFileName(s.Path)))
                .Select(s => (s.Path, s.Stripped));
        }

        return Directory.EnumerateFiles(Path.Combine(Root, under), glob, SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(p => (Path.GetRelativePath(Root, p).Replace('\\', '/'), StripComments(File.ReadAllText(p))));
    }

    private static string Code(string text) => text;

    private static readonly System.Buffers.SearchValues<char> InterestingChars =
        System.Buffers.SearchValues.Create(['/', '"', '\r', '\n']);

    // Linear O(N) chunk-copying stripper matching the previous regex semantics: whole-line // comments,
    // trailing // comments on lines without a quote before //, and /* ... */ block comments.
    private static string StripComments(string text)
    {
        var span = text.AsSpan();
        if (span.IndexOf('/') < 0)
        {
            return text;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        var seenQuoteOnLine = false;
        var onlyWhitespaceOnLine = true;
        while (i < span.Length)
        {
            var rel = span[i..].IndexOfAny(InterestingChars);
            if (rel < 0)
            {
                sb.Append(span[i..]);
                break;
            }

            if (rel > 0)
            {
                var chunk = span.Slice(i, rel);
                if (onlyWhitespaceOnLine)
                {
                    foreach (var ch in chunk)
                    {
                        if (ch is not ' ' and not '\t')
                        {
                            onlyWhitespaceOnLine = false;
                            break;
                        }
                    }
                }

                sb.Append(chunk);
                i += rel;
            }

            var c = span[i];
            if (c is '\r' or '\n')
            {
                sb.Append(c);
                seenQuoteOnLine = false;
                onlyWhitespaceOnLine = true;
                i++;
                continue;
            }

            if (c == '/' && i + 1 < span.Length)
            {
                var next = span[i + 1];
                if (next == '/' && (onlyWhitespaceOnLine || !seenQuoteOnLine))
                {
                    if (onlyWhitespaceOnLine)
                    {
                        while (sb.Length > 0 && sb[^1] is ' ' or '\t')
                        {
                            sb.Length--;
                        }
                    }

                    i += 2;
                    var eol = span[i..].IndexOfAny('\r', '\n');
                    i = eol < 0 ? span.Length : i + eol;
                    continue;
                }

                if (next == '*')
                {
                    i += 2;
                    var end = span[i..].IndexOf("*/");
                    i = end < 0 ? span.Length : i + end + 2;
                    continue;
                }
            }

            if (c == '"')
            {
                seenQuoteOnLine = true;
            }

            onlyWhitespaceOnLine = false;
            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static void AssertNone(IEnumerable<string> offenders, string why) =>
        Assert.True(!offenders.Any(), why + "\n" + string.Join("\n", offenders));

    [Fact]
    public void No_ASP_NET_rate_limiter()
    {
        // UseRateLimiter keeps a 100 ms heartbeat alive for the life of the process, even with no
        // policy: it was the largest source of idle wakeups. Sign-in throttling is LoginRateLimit.
        AssertNone(
            Sources().Where(s => AspNetRateLimiter().IsMatch(Code(s.Text))).Select(s => s.Path),
            "Use LoginRateLimit, not AddRateLimiter/UseRateLimiter.");
    }

    [Fact]
    public void ImageSharp_stays_out()
    {
        // ImageSharp 4.x needs a Six Labors license key in Release builds. Images go through
        // NetVips (Raster, ImageCodec) instead.
        AssertNone(
            new[] { "src", "tests", "distribution" }
                .Select(d => Path.Combine(Root, d))
                .Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.csproj", SearchOption.AllDirectories))
                .Concat(Directory.EnumerateFiles(Root, "*.csproj", SearchOption.TopDirectoryOnly))
                .Concat(Directory.EnumerateFiles(Root, "Directory.*.props", SearchOption.TopDirectoryOnly))
                .Where(p => File.ReadAllText(p).Contains("SixLabors", StringComparison.OrdinalIgnoreCase))
                .Select(p => Path.GetRelativePath(Root, p)),
            "Do not reintroduce ImageSharp (SixLabors): it needs a license key in Release. Use NetVips.");
    }

    [Fact]
    public void Permissions_are_never_tested_with_HasFlag()
    {
        // Admin holds only its own bit, so HasFlag(AddSeries) is false for an admin. A variable
        // argument counts too wherever the file deals in permissions.
        AssertNone(
            Sources().Where(s => Code(s.Text) is var code && code.Contains("MakiPermission") && PermissionHasFlag().IsMatch(code))
                .Select(s => s.Path),
            "Test permissions with MakiPermissions.Grants, never HasFlag.");
    }

    [Fact]
    public void Drop_folder_polls_and_never_watches()
    {
        // Watchers see nothing on SMB/NFS shares or Docker Desktop bind mounts.
        AssertNone(
            Sources("DropFolder*.cs").Where(s => Code(s.Text).Contains("FileSystemWatcher")).Select(s => s.Path),
            "The drop folder is polled; FileSystemWatcher misses network and bind mounts.");
    }

    [Fact]
    public void Notes_queries_keep_their_query_filters()
    {
        // IgnoreQueryFilters drops the nested Series filter too, so a count leaks hidden series.
        AssertNone(
            Sources("Notes*.cs").Where(s => Code(s.Text).Contains("IgnoreQueryFilters")).Select(s => s.Path),
            "Notes queries must not use IgnoreQueryFilters.");
    }

    [Fact]
    public void Komga_dtos_write_every_field()
    {
        // The Mihon extension uses kotlinx.serialization, which rejects a missing key even for a nullable property.
        AssertNone(
            Sources("KomgaDtos.cs").Where(s => Code(s.Text).Contains("JsonIgnore")).Select(s => s.Path),
            "Komga DTOs must always write every field; no [JsonIgnore].");
    }

    [Fact]
    public void Resetting_an_authenticator_clears_the_totp_replay_guard()
    {
        var offenders = new List<string>();
        foreach (var (path, text) in Sources())
        {
            var lines = Code(text).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("ResetAuthenticatorKeyAsync(") &&
                    !lines.Skip(i + 1).Take(8).Any(l => l.Contains("TotpReplayGuard.ClearAsync")))
                {
                    offenders.Add($"{path}: {lines[i].Trim()}");
                }
            }
        }

        AssertNone(offenders, "Clear the last accepted step after a key reset, or a code of the new key in the same step is refused.");
    }

    [Fact]
    public void Every_queue_row_records_its_origin()
    {
        var offenders = new List<string>();
        foreach (var (path, text) in Sources())
        {
            // Explicit (new DownloadQueueItem { }) and target-typed (DownloadQueueItem x = new() { },
            // DownloadQueueItem M(...) => new() { }) construction alike need an initializer that sets Origin.
            var code = Code(text);
            foreach (Match m in QueueItemConstruction().Matches(code))
            {
                var body = InitializerAfter(code, m.Index + m.Length);
                if (body is null || !body.Contains("Origin ="))
                {
                    offenders.Add($"{path}: {m.Value.Trim()}");
                }
            }
        }

        AssertNone(offenders, "Set DownloadQueueItem.Origin on every enqueue path; Activity and the inbox group by it.");
    }

    [Fact]
    public void Chapter_number_parser_takes_no_language_profile()
    {
        var parser = Sources("ChapterNumberParser.cs").Single();

        Assert.DoesNotMatch(@"\b(NameParsingProfile|ReleaseMarkers)\b", Code(parser.Text));
    }

    [Fact]
    public void User_tags_are_never_read_through_skip_navigation()
    {
        // SelectMany over a skip navigation compiles to SQL APPLY, which SQLite rejects at runtime.
        AssertNone(
            Sources().Where(s => UserTagsSelectMany().IsMatch(Code(s.Text))).Select(s => s.Path),
            "Query user tags through db.SeriesTags.");
    }

    [Fact]
    public void Health_does_not_call_into_the_chapter_controller()
    {
        AssertNone(
            Sources("Health*.cs").Where(s => Code(s.Text).Contains("ChapterController")).Select(s => s.Path),
            "Health repairs go through services, not ChapterController.");
    }

    [Fact]
    public void Archive_health_analyzer_never_buffers_into_a_plain_MemoryStream()
    {
        var analyzer = Sources("ArchiveHealthAnalyzer.cs").Single();

        Assert.DoesNotContain("new MemoryStream(", Code(analyzer.Text));
    }

    [Fact]
    public void Series_are_created_in_two_places_that_apply_auto_tag_rules()
    {
        string[] allowed = ["src/Maki.Api/Services/SeriesCreationService.cs", "src/Maki.Api/Services/LibraryImportService.cs"];
        var creators = Sources().Where(s => SeriesAdd().IsMatch(Code(s.Text))).Select(s => s.Path).ToList();

        AssertNone(creators.Except(allowed), "A new place that adds a Series must run ApplyOnAddAsync, then join this list.");
        Assert.All(allowed, p => Assert.Contains("ApplyOnAddAsync", StripComments(File.ReadAllText(Path.Combine(Root, p)))));
    }

    [Fact]
    public void Core_takes_no_infrastructure_dependency()
    {
        string[] banned = ["Maki.Data", "Maki.Api", "Maki.Sources", "Maki.Metadata", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore"];
        var references = typeof(Chapter).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        AssertNone(references.Where(r => banned.Any(b => r.StartsWith(b, StringComparison.Ordinal))), "Maki.Core is the domain layer.");
    }

    [Fact]
    public void Ambient_culture_is_never_set()
    {
        // Culture is process and thread wide and changes what decimal.Parse and ToString("0.###")
        // mean, so a German request would corrupt chapter numbers. Requests carry IRequestLocale.
        AssertNone(
            Sources().Where(s => AmbientCulture().IsMatch(Code(s.Text))).Select(s => s.Path),
            "Never call UseRequestLocalization or assign CurrentCulture/CurrentUICulture.");
    }

    [GeneratedRegex(@"\bUseRequestLocalization\b|\bCurrent(UI)?Culture\s*=[^=]|\bDefaultThreadCurrent(UI)?Culture\s*=[^=]")]
    private static partial Regex AmbientCulture();

    [GeneratedRegex(@"\b(AddRateLimiter|UseRateLimiter)\b")]
    private static partial Regex AspNetRateLimiter();

    // The text inside the braces that open at or after start, or null when the next token is not "{".
    private static string? InitializerAfter(string code, int start)
    {
        var i = start;
        while (i < code.Length && char.IsWhiteSpace(code[i]))
        {
            i++;
        }

        if (i >= code.Length || code[i] != '{')
        {
            return null;
        }

        var depth = 0;
        for (var j = i; j < code.Length; j++)
        {
            if (code[j] == '{')
            {
                depth++;
            }
            else if (code[j] == '}' && --depth == 0)
            {
                return code[(i + 1)..j];
            }
        }

        return null;
    }

    [GeneratedRegex(@"new DownloadQueueItem\b(\s*\(\s*\))?(?!\s*\[)|\bDownloadQueueItem\s+\w+\s*(=|\([^)]*\)\s*=>)\s*new\s*\(\s*\)")]
    private static partial Regex QueueItemConstruction();

    [GeneratedRegex(@"\.HasFlag\(\s*(MakiPermission\.|[a-z_]\w*\s*\))")]
    private static partial Regex PermissionHasFlag();

    [GeneratedRegex(@"SelectMany\(\s*\w+\s*=>\s*\w+\.UserTags")]
    private static partial Regex UserTagsSelectMany();

    [GeneratedRegex(@"\.Series\.Add(Range)?(Async)?\(")]
    private static partial Regex SeriesAdd();
}
