using System.Runtime.CompilerServices;

namespace Maki.Api.Tests;

internal static class TestEnvironment
{
    /// <summary>
    /// Every WebApplicationFactory host here boots on an empty config dir, which would otherwise
    /// start the MangaBaka dump download five seconds in, and the startup sequence would pull the
    /// artifact downloads into the first seconds of every host.
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        Environment.SetEnvironmentVariable("MAKI_DUMP_BOOT_DOWNLOAD", "0");
        Environment.SetEnvironmentVariable(Maki.Api.Jobs.StartupSequence.DisableVariable, "0");
        Environment.SetEnvironmentVariable(Maki.Api.Services.StartupIdleTrimService.DisableVariable, "0");
    }
}
