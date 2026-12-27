using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Storage;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Maki.Api.Tests.FaultInjection;

/// <summary>
/// Step 4 / Lane 2 / Operation 6 fault-injection tests:
/// BackupService.CreateAsync (online SQLite backup -> .zip.partial -> Flush -> File.Move -> PruneAsync),
/// BackupService.StagePendingRestoreFromFileAsync / StagePendingRestoreFromUploadAsync (CarryRevocationsForward, SwapIntoPending),
/// RestoreBootstrap.ApplyPendingRestore (live -> .pre-restore -> staged -> EnsureOpens -> RollBack -> ApplyStagedConfig -> delete pending),
/// RestoreBootstrap.PurgeStalePreRestoreCopies.
/// </summary>
public sealed class Op6BackupRestoreFaultTests(ITestOutputHelper output)
{
    private const string SentinelTitleOld = "Original Live Series";
    private const string SentinelTitleBackup = "Series In Backup";
    private const string SentinelKeyHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal sealed record Op6ChildPayload(string Scenario, string BackupName);

    private static BackupService CreateBackupService(FaultWorkspace ws, MakiDbContext db, FakeAppSettings? settings = null) =>
        new(ws.Paths, db, settings ?? new FakeAppSettings(), new TestLocalizer(), NullLogger<BackupService>.Instance)
        {
            DropCache = _ => { },
        };

    private static void SeedLiveConfigAndDb(FaultWorkspace ws, string seriesTitle, int port = 8990, string bindAddress = "127.0.0.1", string? extraSetting = "live")
    {
        var cfg = new JsonObject
        {
            [nameof(ConfigFile.Port)] = port,
            [nameof(ConfigFile.BindAddress)] = bindAddress,
            ["Marker"] = extraSetting,
        };
        File.WriteAllText(ws.Paths.ConfigFile, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        using var db = ws.NewContext();
        if (!db.RootFolders.Any())
        {
            db.RootFolders.Add(new RootFolder { Path = ws.LibraryDir });
            db.SaveChanges();
        }

        var rootId = db.RootFolders.First().Id;
        var user = db.Users.FirstOrDefault();
        if (user is null)
        {
            user = new MakiUser { UserName = "admin", NormalizedUserName = "ADMIN" };
            db.Users.Add(user);
            db.SaveChanges();
        }

        db.Series.Add(new Series
        {
            Title = seriesTitle,
            SortTitle = seriesTitle.ToLowerInvariant(),
            FolderName = seriesTitle,
            RootFolderId = rootId,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        if (!db.UserApiKeys.Any(k => k.KeyHash == SentinelKeyHash))
        {
            db.UserApiKeys.Add(new UserApiKey
            {
                UserId = user.Id,
                Name = "test-key",
                KeyHash = SentinelKeyHash,
                Prefix = "mk_0123",
                Scope = UserApiKeyScope.Full,
                CreatedAt = DateTime.UtcNow.AddDays(-2),
                RevokedAt = null,
            });
        }

        db.SaveChanges();

        // TestDb.TemplateBytes is built with EnsureCreated(), so populate __EFMigrationsHistory
        // with the latest known migration id so BackupService.ValidateDatabase & RestoreBootstrap accept it.
        var latestMigration = db.Database.GetMigrations().Last();
        using var conn = new SqliteConnection($"Data Source={ws.DbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                "ProductVersion" TEXT NOT NULL
            );
            INSERT OR IGNORE INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ($id, '10.0.0');
            """;
        cmd.Parameters.AddWithValue("$id", latestMigration);
        cmd.ExecuteNonQuery();
    }

    private static async Task<string> CreateBaselineBackupZipAsync(FaultWorkspace ws, string kind = "manual")
    {
        await using var db = ws.NewContext();
        var info = await CreateBackupService(ws, db).CreateAsync(kind, CancellationToken.None);
        return info.Name;
    }

    private static void RevokeSentinelKey(FaultWorkspace ws)
    {
        using var db = ws.NewContext();
        var key = db.UserApiKeys.Single(k => k.KeyHash == SentinelKeyHash);
        key.RevokedAt = DateTime.UtcNow;
        db.SaveChanges();
    }

    private static List<InvariantViolation> CheckConfigDirInvariants(
        FaultWorkspace ws,
        bool checkNoLeftoverTemps = true,
        IReadOnlySet<string>? existingBackupNames = null)
    {
        ws.ClearDbPools();
        var violations = new List<InvariantViolation>();
        violations.AddRange(FaultInvariants.CheckRule2_NoHalfWrittenFinalFiles(ws));

        if (existingBackupNames is not null)
        {
            foreach (var name in existingBackupNames)
            {
                var path = Path.Combine(ws.Paths.BackupDir, name);
                if (!File.Exists(path))
                {
                    violations.Add(new InvariantViolation(1, $"Pre-existing backup '{name}' was lost or deleted."));
                }
            }
        }

        if (checkNoLeftoverTemps)
        {
            violations.AddRange(FaultInvariants.CheckRule5_NoLeftoverTempFiles(ws));

            // Also check restore staging/previous dirs directly in ConfigDir (HousekeepingJob sweeps RestoreLeftovers > 1 day)
            foreach (var pattern in BackupService.RestoreLeftovers)
            {
                foreach (var dir in Directory.EnumerateDirectories(ws.ConfigDir, pattern))
                {
                    violations.Add(new InvariantViolation(5,
                        $"Leftover restore staging dir after housekeeping: '{Path.GetFileName(dir)}'."));
                }
            }
        }

        return violations;
    }

    private static void AgeBackupAndRestoreLeftovers(FaultWorkspace ws)
    {
        FaultWorkspace.AgeFilesUnder(ws.Paths.BackupDir, TimeSpan.FromDays(2));
        foreach (var pattern in BackupService.RestoreLeftovers)
        {
            foreach (var dir in Directory.EnumerateDirectories(ws.ConfigDir, pattern))
            {
                FaultWorkspace.AgeFilesUnder(dir, TimeSpan.FromDays(2));
                Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-2));
            }
        }

        var cfgTmp = ws.Paths.ConfigFile + ".tmp";
        if (File.Exists(cfgTmp))
        {
            File.SetLastWriteTimeUtc(cfgTmp, DateTime.UtcNow.AddDays(-2));
        }
    }

    private static IReadOnlyList<int> SelectSteps(int totalSteps, int maxFastSteps = 6)
    {
        if (totalSteps <= 0)
        {
            return [];
        }

        if (FaultRecoveryRunner.IsFullSweepEnabled || totalSteps <= maxFastSteps)
        {
            return Enumerable.Range(1, totalSteps).ToList();
        }

        var picked = new SortedSet<int> { 1, totalSteps };
        for (var i = 1; i < maxFastSteps - 1; i++)
        {
            picked.Add(1 + (int)Math.Round(i * (totalSteps - 1.0) / (maxFastSteps - 1.0)));
        }

        return picked.ToList();
    }

    private async Task<int> DiscoverStepsAsync(Func<FaultWorkspace, Task> run)
    {
        using var ws = FaultWorkspace.Create();
        using var controller = new FaultController(targetStep: int.MaxValue, CutMode.None, ws);
        using (controller.Activate())
        {
            await run(ws);
        }

        output.WriteLine($"Baseline steps ({controller.TotalSteps}): {string.Join(", ", controller.StepsSeen)}");
        return controller.TotalSteps;
    }

    private static void AssertSqliteHasSeriesTitle(string dbPath, string expectedTitle)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Series WHERE Title = $t";
        cmd.Parameters.AddWithValue("$t", expectedTitle);
        var count = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.True(count > 0, $"Expected Series '{expectedTitle}' in {dbPath}.");
    }

    // -------------------------------------------------------------------------
    // Child process entry point for real SIGKILL ProcessDeath sweeps
    // -------------------------------------------------------------------------
    internal static async Task ChildEntry(string[] args)
    {
        var ws = FaultWorkspace.OpenExisting(args[0], args[1], args[2], args[3], args[4]);
        var cutStep = int.Parse(args[5]);
        var markerFile = args[6];
        var payload = JsonSerializer.Deserialize<Op6ChildPayload>(await File.ReadAllTextAsync(args[7]))!;

        using var controller = new FaultController(cutStep, CutMode.ProcessDeath, ws, markerFile);
        using var scope = controller.Activate(processGlobal: true);

        switch (payload.Scenario)
        {
            case "backup-create":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                var settings = new FakeAppSettings();
                settings.Set(SettingKeys.BackupRetention, "2");
                await CreateBackupService(ws, db, settings).CreateAsync("manual", CancellationToken.None);
                break;
            }
            case "stage-file":
            {
                await using var db = ws.NewContext(interceptFaults: true);
                await CreateBackupService(ws, db).StagePendingRestoreFromFileAsync(payload.BackupName, CancellationToken.None);
                break;
            }
            case "stage-upload":
            {
                var zipPath = Path.Combine(ws.Paths.BackupDir, payload.BackupName);
                await using var upload = File.OpenRead(zipPath);
                await using var db = ws.NewContext(interceptFaults: true);
                await CreateBackupService(ws, db).StagePendingRestoreFromUploadAsync(upload, CancellationToken.None);
                break;
            }
            case "restore-boot":
            {
                RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown Op6 child scenario '{payload.Scenario}'.");
        }
    }

    // -------------------------------------------------------------------------
    // 1. BackupService.CreateAsync (snapshot -> .zip.partial -> flush -> rename -> prune)
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    [InlineData(nameof(CutMode.ProcessDeath))]
    public async Task BackupCreate_SurvivesEveryCutAndHousekeepingSweepsLeftovers(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var settings = new FakeAppSettings();
        settings.Set(SettingKeys.BackupRetention, "2");

        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            SeedLiveConfigAndDb(ws, SentinelTitleOld);
            await CreateBaselineBackupZipAsync(ws, "manual");
            await Task.Delay(5);
            await CreateBaselineBackupZipAsync(ws, "manual");
            await Task.Delay(5);
            await using var db = ws.NewContext(interceptFaults: true);
            await CreateBackupService(ws, db, settings).CreateAsync("manual", CancellationToken.None);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            SeedLiveConfigAndDb(ws, SentinelTitleOld);
            var existing1 = await CreateBaselineBackupZipAsync(ws, "manual");
            await Task.Delay(5);
            var existing2 = await CreateBaselineBackupZipAsync(ws, "manual");
            await Task.Delay(5);
            var keepOldest = new HashSet<string> { existing2 }; // newest pre-existing must always survive!

            string? err = null;
            string stepName = $"step-{step}";
            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op6ChildPayload("backup-create", ""));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op6BackupRestoreFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        await CreateBackupService(ws, db, settings).CreateAsync("manual", CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, settings, runHousekeeping: true, ageTempFilesForHousekeeping: true);

            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true, existingBackupNames: keepOldest);

            // Rule 4: retry backup creation succeeds and produces a readable zip.
            try
            {
                await using var db = ws.NewContext();
                var retry = await CreateBackupService(ws, db, settings).CreateAsync("manual", CancellationToken.None);
                using var zip = ZipFile.OpenRead(Path.Combine(ws.Paths.BackupDir, retry.Name));
                if (zip.GetEntry("maki.db") is null)
                {
                    violations.Add(new InvariantViolation(4, $"Retry backup '{retry.Name}' missing maki.db."));
                }
            }
            catch (Exception ex)
            {
                violations.Add(new InvariantViolation(4, $"Retry backup failed after cut '{stepName}': {ex.Message}"));
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult("Op6.BackupCreate", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 2. StagePendingRestore (from file & upload, overwriting existing pending, CarryRevocationsForward)
    // -------------------------------------------------------------------------
    [Theory(Skip = "BREAK-19: BackupService.SwapIntoPending moves existing restore-pending outside try/catch, stranding it in .restore-previous-* on cut (BackupService.cs:454-465)")]
    [InlineData(nameof(CutMode.Exception), false)]
    [InlineData(nameof(CutMode.SimulatedNoSpace), false)]
    [InlineData(nameof(CutMode.ProcessDeath), false)]
    [InlineData(nameof(CutMode.Exception), true)]
    [InlineData(nameof(CutMode.SimulatedNoSpace), true)]
    [InlineData(nameof(CutMode.ProcessDeath), true)]
    public async Task StagePendingRestore_SurvivesEveryCutAndPreservesLiveDbAndRevocations(string modeName, bool fromUpload)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            SeedLiveConfigAndDb(ws, SentinelTitleBackup);
            var backup = await CreateBaselineBackupZipAsync(ws);
            // Stage once so SwapIntoPending also executes the existing-restore-pending swap branch!
            await using (var db1 = ws.NewContext())
            {
                await CreateBackupService(ws, db1).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
            }
            RevokeSentinelKey(ws);
            await using var db2 = ws.NewContext(interceptFaults: true);
            if (fromUpload)
            {
                await using var upload = File.OpenRead(Path.Combine(ws.Paths.BackupDir, backup));
                await CreateBackupService(ws, db2).StagePendingRestoreFromUploadAsync(upload, CancellationToken.None);
            }
            else
            {
                await CreateBackupService(ws, db2).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
            }
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            SeedLiveConfigAndDb(ws, SentinelTitleBackup);
            var backup = await CreateBaselineBackupZipAsync(ws);
            // Seed an existing pending restore so SwapIntoPending moves it aside.
            await using (var db1 = ws.NewContext())
            {
                await CreateBackupService(ws, db1).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
            }
            // Now revoke the key in live DB; any newly completed stage must carry it forward.
            RevokeSentinelKey(ws);

            string? err = null;
            string stepName = $"step-{step}";
            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op6ChildPayload(fromUpload ? "stage-upload" : "stage-file", backup));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op6BackupRestoreFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        if (fromUpload)
                        {
                            await using var upload = File.OpenRead(Path.Combine(ws.Paths.BackupDir, backup));
                            await CreateBackupService(ws, db).StagePendingRestoreFromUploadAsync(upload, CancellationToken.None);
                        }
                        else
                        {
                            await CreateBackupService(ws, db).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
                        }
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, new FakeAppSettings(), runHousekeeping: true, ageTempFilesForHousekeeping: true);

            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true, existingBackupNames: new HashSet<string> { backup });

            // Rule 1/2: Live DB must still have the revoked key and intact integrity.
            using (var db = ws.NewContext())
            {
                var key = db.UserApiKeys.Single(k => k.KeyHash == SentinelKeyHash);
                if (key.RevokedAt is null)
                {
                    violations.Add(new InvariantViolation(1, $"Live DB API key revocation was lost after cut '{stepName}'."));
                }
            }

            // If restore-pending disappeared between moving old out and moving new in, check!
            var stagedDb = Path.Combine(ws.Paths.RestorePendingDir, "maki.db");
            if (!File.Exists(stagedDb))
            {
                violations.Add(new InvariantViolation(3,
                    $"Existing restore-pending was lost during SwapIntoPending cut at '{stepName}' (moved old out before new was moved in)."));
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult(fromUpload ? "Op6.StageRestoreUpload" : "Op6.StageRestoreFile", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 3. RestoreBootstrap.ApplyPendingRestore (swap live -> .pre-restore, verify, config swap, rollback)
    // -------------------------------------------------------------------------
    [Theory(Skip = "BREAK-02: RestoreBootstrap.ApplyPendingRestore loses live DB and deletes restore-pending if an error fires before renamed.Add(live) (RestoreBootstrap.cs:47-53, 78-84)")]
    [InlineData(nameof(CutMode.Exception))]
    [InlineData(nameof(CutMode.SimulatedNoSpace))]
    public async Task RestoreBootstrap_ApplyPendingRestore_SurvivesEveryCut(string modeName) =>
        await RunRestoreBootstrapSweepAsync(modeName);

    [Fact(Skip = "BREAK-22: RestoreBootstrap.ApplyStagedConfig leaves config.json.tmp unswept by HousekeepingJob after SIGKILL (RestoreBootstrap.cs:130-132)")]
    public async Task RestoreBootstrap_ApplyPendingRestore_ProcessDeath() =>
        await RunRestoreBootstrapSweepAsync(nameof(CutMode.ProcessDeath));

    private async Task RunRestoreBootstrapSweepAsync(string modeName)
    {
        var mode = Enum.Parse<CutMode>(modeName);
        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            await PrepareStagedRestoreWorkspaceAsync(ws);
            RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps))
        {
            using var ws = FaultWorkspace.Create();
            await PrepareStagedRestoreWorkspaceAsync(ws);

            string? err = null;
            string stepName = $"step-{step}";
            if (mode == CutMode.ProcessDeath)
            {
                var payload = JsonSerializer.Serialize(new Op6ChildPayload("restore-boot", ""));
                var child = await FaultController.RunChildProcessAsync(ws, typeof(Op6BackupRestoreFaultTests), nameof(ChildEntry), step, payload);
                stepName = child.CutStepName ?? stepName;
            }
            else
            {
                using var controller = new FaultController(step, mode, ws);
                try
                {
                    using (controller.Activate())
                    {
                        RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }

                stepName = controller.TriggeredStepName ?? stepName;
            }

            // Simulate next boot (which re-runs ApplyPendingRestore if restore-pending/maki.db still exists)
            ws.ClearDbPools();
            RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, new FakeAppSettings(), runHousekeeping: true, ageTempFilesForHousekeeping: true);

            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true);

            // Live DB must exist, be readable, and contain EITHER the old live series OR the backup series (never empty/gone!).
            if (!File.Exists(ws.DbPath))
            {
                violations.Add(new InvariantViolation(1, $"Live maki.db is missing after restore-boot cut '{stepName}' and restart!"));
            }
            else
            {
                try
                {
                    using var conn = new SqliteConnection($"Data Source={ws.DbPath};Mode=ReadOnly;Pooling=False");
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Title FROM Series";
                    var titles = new List<string>();
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) titles.Add(r.GetString(0));
                    if (!titles.Contains(SentinelTitleBackup) && !titles.Contains(SentinelTitleOld))
                    {
                        violations.Add(new InvariantViolation(1, $"Neither backup nor live series found after restore-boot cut '{stepName}'. Titles=[{string.Join(", ", titles)}]"));
                    }
                }
                catch (Exception ex)
                {
                    violations.Add(new InvariantViolation(2, $"Live DB unreadable after restore-boot cut '{stepName}': {ex.Message}"));
                }
            }

            // Live config.json must ALWAYS preserve host Port=9001 and BindAddress="0.0.0.0" (never overwritten by backup's 8990/"127.0.0.1"!)
            if (File.Exists(ws.Paths.ConfigFile))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(ws.Paths.ConfigFile))!.AsObject();
                    if (node[nameof(ConfigFile.Port)]?.GetValue<int>() != 9001)
                    {
                        violations.Add(new InvariantViolation(3, $"Host Port was not preserved after restore-boot cut '{stepName}': got {node[nameof(ConfigFile.Port)]}"));
                    }
                    if (node[nameof(ConfigFile.BindAddress)]?.GetValue<string>() != "0.0.0.0")
                    {
                        violations.Add(new InvariantViolation(3, $"Host BindAddress was not preserved after restore-boot cut '{stepName}': got {node[nameof(ConfigFile.BindAddress)]}"));
                    }
                }
                catch (Exception ex)
                {
                    violations.Add(new InvariantViolation(2, $"config.json unreadable after restore-boot cut '{stepName}': {ex.Message}"));
                }
            }

            outcomes.Add(new StepAuditOutcome(step, stepName, mode, false, violations, err));
        }

        var sweep = new SweepResult("Op6.RestoreBootstrap", mode, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    // -------------------------------------------------------------------------
    // 4. RestoreBootstrap rollback on bad / corrupt / newer-schema staged DB
    // -------------------------------------------------------------------------
    [Theory]
    [InlineData("corrupt")]
    [InlineData("future-migration")]
    public void RestoreBootstrap_RollsBackOnBadStagedDatabase(string kind)
    {
        using var ws = FaultWorkspace.Create();
        SeedLiveConfigAndDb(ws, SentinelTitleOld, port: 9001, bindAddress: "0.0.0.0", extraSetting: "live");

        Directory.CreateDirectory(ws.Paths.RestorePendingDir);
        var stagedDb = Path.Combine(ws.Paths.RestorePendingDir, "maki.db");
        if (kind == "corrupt")
        {
            File.WriteAllText(stagedDb, "not a sqlite database at all");
        }
        else
        {
            File.Copy(ws.DbPath, stagedDb, overwrite: true);
            using var conn = new SqliteConnection($"Data Source={stagedDb};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('20991231235959_FutureMigration', '99.0.0')";
            cmd.ExecuteNonQuery();
        }

        File.WriteAllText(
            Path.Combine(ws.Paths.RestorePendingDir, "config.json"),
            JsonSerializer.Serialize(new { Port = 7777, BindAddress = "127.0.0.1", Marker = "bad-backup" }));

        RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);

        Assert.False(Directory.Exists(ws.Paths.RestorePendingDir));
        AssertSqliteHasSeriesTitle(ws.DbPath, SentinelTitleOld);
        var cfg = JsonNode.Parse(File.ReadAllText(ws.Paths.ConfigFile))!.AsObject();
        Assert.Equal("live", cfg["Marker"]?.GetValue<string>());
        Assert.Equal(9001, cfg[nameof(ConfigFile.Port)]?.GetValue<int>());
        output.WriteLine($"PASS: RestoreBootstrap rolled back cleanly for '{kind}'.");
    }

    // -------------------------------------------------------------------------
    // 5. PurgeStalePreRestoreCopies respects 7-day age cutoff
    // -------------------------------------------------------------------------
    [Fact]
    public void RestoreBootstrap_PurgeStalePreRestoreCopies_RespectsRetention()
    {
        using var ws = FaultWorkspace.Create();
        SeedLiveConfigAndDb(ws, SentinelTitleOld);
        var preMain = ws.DbPath + RestoreBootstrap.PreRestoreSuffix;
        var preWal = ws.DbPath + "-wal" + RestoreBootstrap.PreRestoreSuffix;
        File.Copy(ws.DbPath, preMain);
        File.WriteAllText(preWal, "wal");

        // Fresh copy must stay.
        RestoreBootstrap.PurgeStalePreRestoreCopies(ws.Paths, TimeSpan.FromDays(7), NullLogger.Instance);
        Assert.True(File.Exists(preMain));
        Assert.True(File.Exists(preWal));

        // Expired main DB removes both main and -wal together.
        File.SetLastWriteTimeUtc(preMain, DateTime.UtcNow.AddDays(-8));
        RestoreBootstrap.PurgeStalePreRestoreCopies(ws.Paths, TimeSpan.FromDays(7), NullLogger.Instance);
        Assert.False(File.Exists(preMain));
        Assert.False(File.Exists(preWal));
    }

    // -------------------------------------------------------------------------
    // 6. macOS hdiutil real ENOSPC on ConfigDir (FullDiskDatabase)
    // -------------------------------------------------------------------------
    [MacOsFact]
    public async Task BackupCreate_RealFullDiskDatabase_SurvivesEnospc()
    {
        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            SeedLiveConfigAndDb(ws, SentinelTitleOld);
            await using var db = ws.NewContext(interceptFaults: true);
            await CreateBackupService(ws, db).CreateAsync("manual", CancellationToken.None);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps, maxFastSteps: 3))
        {
            using var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 12);
            SeedLiveConfigAndDb(ws, SentinelTitleOld);
            var existing = await CreateBaselineBackupZipAsync(ws, "manual");
            string? err = null;
            string stepName = $"step-{step}";

            using (var controller = new FaultController(step, CutMode.FullDiskDatabase, ws))
            {
                try
                {
                    using (controller.Activate())
                    {
                        await using var db = ws.NewContext(interceptFaults: true);
                        await CreateBackupService(ws, db).CreateAsync("manual", CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    stepName = controller.TriggeredStepName ?? stepName;
                    controller.RestoreShareOrDisk();
                }
            }

            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, new FakeAppSettings(), runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true, existingBackupNames: new HashSet<string> { existing });
            outcomes.Add(new StepAuditOutcome(step, stepName, CutMode.FullDiskDatabase, false, violations, err));
        }

        var sweep = new SweepResult("Op6.BackupCreate", CutMode.FullDiskDatabase, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    [MacOsFact]
    public async Task RestoreBootstrap_RealFullDiskDatabase_SurvivesEnospc()
    {
        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            await PrepareStagedRestoreWorkspaceAsync(ws);
            RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps, maxFastSteps: 3))
        {
            using var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 12);
            await PrepareStagedRestoreWorkspaceAsync(ws);
            string? err = null;
            string stepName = $"step-{step}";

            using (var controller = new FaultController(step, CutMode.FullDiskDatabase, ws))
            {
                try
                {
                    using (controller.Activate())
                    {
                        RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    stepName = controller.TriggeredStepName ?? stepName;
                    controller.RestoreShareOrDisk();
                }
            }

            ws.ClearDbPools();
            RestoreBootstrap.ApplyPendingRestore(ws.Paths, NullLogger.Instance);
            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, new FakeAppSettings(), runHousekeeping: true, ageTempFilesForHousekeeping: true);

            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true);
            AssertSqliteHasSeriesTitle(ws.DbPath, File.Exists(ws.DbPath + RestoreBootstrap.PreRestoreSuffix) ? SentinelTitleBackup : SentinelTitleOld);
            outcomes.Add(new StepAuditOutcome(step, stepName, CutMode.FullDiskDatabase, false, violations, err));
        }

        var sweep = new SweepResult("Op6.RestoreBootstrap", CutMode.FullDiskDatabase, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    [MacOsFact]
    public async Task StagePendingRestore_RealFullDiskDatabase_SurvivesEnospc()
    {
        var totalSteps = await DiscoverStepsAsync(async ws =>
        {
            SeedLiveConfigAndDb(ws, SentinelTitleBackup);
            var backup = await CreateBaselineBackupZipAsync(ws);
            await using var db1 = ws.NewContext();
            await CreateBackupService(ws, db1).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
            RevokeSentinelKey(ws);
            await using var db2 = ws.NewContext(interceptFaults: true);
            await using var upload = File.OpenRead(Path.Combine(ws.Paths.BackupDir, backup));
            await CreateBackupService(ws, db2).StagePendingRestoreFromUploadAsync(upload, CancellationToken.None);
        });

        var outcomes = new List<StepAuditOutcome>();
        foreach (var step in SelectSteps(totalSteps, maxFastSteps: 3))
        {
            using var ws = FaultWorkspace.Create(configDiskImage: true, diskImageSizeMb: 12);
            SeedLiveConfigAndDb(ws, SentinelTitleBackup);
            var backup = await CreateBaselineBackupZipAsync(ws);
            await using (var db1 = ws.NewContext())
            {
                await CreateBackupService(ws, db1).StagePendingRestoreFromFileAsync(backup, CancellationToken.None);
            }
            RevokeSentinelKey(ws);
            string? err = null;
            string stepName = $"step-{step}";

            using (var controller = new FaultController(step, CutMode.FullDiskDatabase, ws))
            {
                try
                {
                    using (controller.Activate())
                    {
                        await using var db2 = ws.NewContext(interceptFaults: true);
                        await using var upload = File.OpenRead(Path.Combine(ws.Paths.BackupDir, backup));
                        await CreateBackupService(ws, db2).StagePendingRestoreFromUploadAsync(upload, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    err = $"{ex.GetType().Name}: {ex.Message}";
                }
                finally
                {
                    stepName = controller.TriggeredStepName ?? stepName;
                    controller.RestoreShareOrDisk();
                }
            }

            AgeBackupAndRestoreLeftovers(ws);
            await FaultRecoveryRunner.RunStartupRecoveryAsync(ws, new FakeAppSettings(), runHousekeeping: true, ageTempFilesForHousekeeping: true);
            var violations = CheckConfigDirInvariants(ws, checkNoLeftoverTemps: true, existingBackupNames: new HashSet<string> { backup });
            if (!File.Exists(Path.Combine(ws.Paths.RestorePendingDir, "maki.db")))
            {
                violations.Add(new InvariantViolation(3,
                    $"Existing restore-pending was lost during FullDiskDatabase upload stage cut at '{stepName}'."));
            }
            outcomes.Add(new StepAuditOutcome(step, stepName, CutMode.FullDiskDatabase, false, violations, err));
        }

        var sweep = new SweepResult("Op6.StageRestoreUpload", CutMode.FullDiskDatabase, outcomes.Count, outcomes);
        output.WriteLine(sweep.FormatSummary());
        Assert.Empty(sweep.Failures);
    }

    private static async Task PrepareStagedRestoreWorkspaceAsync(FaultWorkspace ws)
    {
        // First build a backup with SentinelTitleBackup and backup config (Port 8990, BindAddress 127.0.0.1).
        SeedLiveConfigAndDb(ws, SentinelTitleBackup, port: 8990, bindAddress: "127.0.0.1", extraSetting: "backup");
        var backupName = await CreateBaselineBackupZipAsync(ws);

        // Now evolve the live DB to SentinelTitleOld and change host Port/BindAddress to 9001 / 0.0.0.0.
        ws.ClearDbPools();
        using (var db = ws.NewContext())
        {
            var s = await db.Series.FirstAsync();
            s.Title = SentinelTitleOld;
            await db.SaveChangesAsync();
        }
        RevokeSentinelKey(ws);
        File.WriteAllText(
            ws.Paths.ConfigFile,
            new JsonObject
            {
                [nameof(ConfigFile.Port)] = 9001,
                [nameof(ConfigFile.BindAddress)] = "0.0.0.0",
                ["Marker"] = "live",
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Stage the backup into restore-pending (which also carries the API key revocation forward).
        await using (var db = ws.NewContext())
        {
            await CreateBackupService(ws, db).StagePendingRestoreFromFileAsync(backupName, CancellationToken.None);
        }
        ws.ClearDbPools();
    }
}
