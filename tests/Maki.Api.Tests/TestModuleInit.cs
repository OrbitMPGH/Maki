using System.Runtime.CompilerServices;
using Maki.Api.Services;
using Maki.Core.Images;

namespace Maki.Api.Tests;

internal static class TestModuleInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        // Maki.Api.Host.Tests and Maki.Api.Startup.Tests reference Maki.Api.Tests for test helpers
        // (CookieSession, TestMigrations); skip unit-test overrides and warm-up in those host processes.
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.GetName().Name is "Maki.Api.Host.Tests" or "Maki.Api.Startup.Tests")
            {
                return;
            }
        }

        // Keep the exact same retry count (3 retries) without sleeping 1.75s per simulated failure.
        UpgradeTrash.MoveBackoff = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
        // Skip the 1.2s / 2s tracker pacing sleeps during tests unless a test overrides it.
        ScrobbleService.DefaultPaceOverride = TimeSpan.Zero;
        // Let parallel API image/OCR/watermark/conversion tests use all cores instead of queuing
        // behind the 4-permit runtime ceiling (gate-blocking tests opt back in with EnforceGateScope).
        ImageWorkGate.BypassInTests = true;
        // Disable SQLite's global malloc accounting mutex before the first connection opens so
        // 32 concurrent in-memory test databases do not serialize on sqlite3_malloc/free.
        try
        {
            SQLitePCL.Batteries_V2.Init();
            SQLitePCL.raw.sqlite3_config(SQLitePCL.raw.SQLITE_CONFIG_MEMSTATUS, 0);
        }
        catch
        {
            // Best-effort: if SQLite was already initialized, fall back to default config.
        }
        // Pre-warm the SQLite template, EF Core runtime model, and NetVips in the background while
        // xUnit is still discovering tests on a single thread so the opening wave does not stall on
        // cold one-time initialization.
        _ = Task.Run(() =>
        {
            try
            {
                using var warmDb = new TestDb();
                using var ctx = warmDb.NewContext();
                _ = ctx.Model;
            }
            catch
            {
            }

            try
            {
                using var px = NetVips.Image.Black(1, 1);
                _ = px.Width;
            }
            catch
            {
            }
        });
    }
}
