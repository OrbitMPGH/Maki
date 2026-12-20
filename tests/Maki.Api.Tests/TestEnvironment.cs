using System.Runtime.CompilerServices;
namespace Maki.Api.Tests;
internal static class TestEnvironment {
    [ModuleInitializer]
    internal static void Init() { Environment.SetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD", "0"); Environment.SetEnvironmentVariable(Maki.Api.Jobs.StartupSequence.DisableVariable, "0"); Environment.SetEnvironmentVariable(Maki.Api.Services.StartupIdleTrimService.DisableVariable, "0"); }
}
