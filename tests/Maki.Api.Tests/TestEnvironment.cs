using System.Runtime.CompilerServices;
namespace Maki.Api.Tests;
internal static class TestEnvironment {
    [ModuleInitializer]
    internal static void Init() { Environment.SetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD", "0"); Environment.SetEnvironmentVariable(StartupSequence.DisableVariable, "0"); Environment.SetEnvironmentVariable(StartupIdleTrimService.DisableVariable, "0"); }
}
