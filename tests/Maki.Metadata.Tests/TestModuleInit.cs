using System.Runtime.CompilerServices;
namespace Maki.Metadata.Tests;
internal static class TestModuleInit {
    [ModuleInitializer]
    internal static void Init() {
        EmbeddingStore.DisableSynchronousForTests = true;
        try { SQLitePCL.Batteries_V2.Init(); SQLitePCL.raw.sqlite3_config(SQLitePCL.raw.SQLITE_CONFIG_MEMSTATUS, 0); }
        catch {
        }
    }
}
