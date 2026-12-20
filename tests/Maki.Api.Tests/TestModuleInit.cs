using System.Runtime.CompilerServices; using Maki.Core.Images;
namespace Maki.Api.Tests;
internal static class TestModuleInit {
    [ModuleInitializer]
    internal static void Init() {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
            if (asm.GetName().Name is "Maki.Api.Host.Tests" or "Maki.Api.Startup.Tests") { return; }
        }
        UpgradeTrash.MoveBackoff = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero]; ScrobbleService.DefaultPaceOverride = TimeSpan.Zero; ImageWorkGate.BypassInTests = true;
        try { SQLitePCL.Batteries_V2.Init(); SQLitePCL.raw.sqlite3_config(SQLitePCL.raw.SQLITE_CONFIG_MEMSTATUS, 0); }
        catch {
        }
        _ = Task.Run(() => { try { using var warmDb = new TestDb(); using var ctx = warmDb.NewContext(); _ = ctx.Model; } catch { } try { using var px = NetVips.Image.Black(1, 1); _ = px.Width; } catch { } });
    }
}
