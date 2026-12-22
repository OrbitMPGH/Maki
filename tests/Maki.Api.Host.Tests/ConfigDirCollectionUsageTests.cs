using System.Reflection;
using Maki.Api.Configuration;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

public sealed class ConfigDirCollectionUsageTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private const byte Call = 0x28;
    private const byte Callvirt = 0x6F;
    private const byte Ldstr = 0x72;
    private const byte Newobj = 0x73;

    private static readonly ConstructorInfo FromEnvironment = typeof(AppPaths).GetConstructor(Type.EmptyTypes)!;
    private static readonly MethodInfo Scanner = typeof(UpgradeWorld).GetMethod(nameof(UpgradeWorld.Scanner))!;
    private static readonly Type[] OneRunPerProcess = [typeof(UpgradeScanService), typeof(UpgradeVolumeSearchJob), typeof(HealthMonitor)];

    private sealed record ScanSummary(List<string> AppPathsOffenders, List<string> ConfigDirOffenders, List<string> OneRunOffenders);

    // Scan every type's IL once and classify all three invariants in a single pass.
    private static readonly Lazy<ScanSummary> CachedScan = new(RunScan);

    private static ScanSummary RunScan()
    {
        var apiTypes = typeof(TestDb).Assembly.GetTypes().Where(t => !t.IsNested);
        var hostTypes = typeof(ConfigDirCollectionUsageTests).Assembly.GetTypes()
            .Where(t => !t.IsNested && t != typeof(ConfigDirCollection) && t != typeof(ConfigDirCollectionUsageTests));
        var startupAssembly = typeof(Maki.Api.Startup.Tests.ConfigDirCollection).Assembly;
        var startupTypes = startupAssembly.GetTypes()
            .Where(t => !t.IsNested && t != typeof(Maki.Api.Startup.Tests.ConfigDirCollection));

        var appPaths = new List<string>();
        var configDir = new List<string>();
        var oneRun = new List<string>();

        foreach (var type in apiTypes.Concat(hostTypes).Concat(startupTypes))
        {
            var usesAppPaths = false;
            var usesConfigDir = false;
            var usesOneRun = false;
            ScanType(type, ref usesAppPaths, ref usesConfigDir, ref usesOneRun);

            if (usesAppPaths)
            {
                appPaths.Add(type.Name);
            }

            var inHostAssembly = type.Assembly == typeof(ConfigDirCollection).Assembly || type.Assembly == startupAssembly;
            if (usesConfigDir && (!inHostAssembly || !InCollection(type, ConfigDirCollection.Name)))
            {
                configDir.Add(type.Name);
            }

            if (usesOneRun && type != typeof(UpgradeWorld) && !InCollection(type, OneRunPerProcessCollection.Name))
            {
                oneRun.Add(type.Name);
            }
        }

        return new ScanSummary(appPaths, configDir, oneRun);
    }

    private static bool InCollection(Type type, string name) => type.GetCustomAttributesData().Any(a =>
        a.AttributeType == typeof(CollectionAttribute) && (string?)a.ConstructorArguments[0].Value == name);

    /// <summary>
    /// Without a directory, AppPaths falls back to MAKI_CONFIG_DIR and then the real
    /// %APPDATA%\Maki, which a test must never write to. Pass the test's own directory instead.
    /// </summary>
    [Fact]
    public void No_test_builds_AppPaths_from_the_environment() => Assert.Empty(CachedScan.Value.AppPathsOffenders);

    [Fact]
    public void Every_class_that_touches_MAKI_CONFIG_DIR_joins_the_config_dir_collection() => Assert.Empty(CachedScan.Value.ConfigDirOffenders);

    [Fact]
    public void Every_class_that_runs_a_one_run_per_process_service_joins_its_collection() => Assert.Empty(CachedScan.Value.OneRunOffenders);

    private static void ScanType(Type type, ref bool usesAppPaths, ref bool usesConfigDir, ref bool usesOneRun)
    {
        var methods = type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All));
        foreach (var method in methods)
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il is null)
            {
                continue;
            }

            // A byte scan rather than a decoder: an operand byte can look like the opcode, so every
            // candidate token is resolved and only a real match counts.
            for (var i = 0; i + 4 < il.Length; i++)
            {
                var op = il[i];
                if (op is not (Call or Callvirt or Ldstr or Newobj))
                {
                    continue;
                }

                var token = BitConverter.ToInt32(il, i + 1);
                try
                {
                    if (op == Ldstr)
                    {
                        if (!usesConfigDir && type.Module.ResolveString(token) == "MAKI_CONFIG_DIR")
                        {
                            usesConfigDir = true;
                        }
                    }
                    else
                    {
                        var member = type.Module.ResolveMethod(token);
                        if (op == Newobj && member is ConstructorInfo c)
                        {
                            if (c == FromEnvironment)
                            {
                                usesAppPaths = true;
                            }

                            if (OneRunPerProcess.Contains(c.DeclaringType))
                            {
                                usesOneRun = true;
                            }
                        }
                        else if (member is MethodInfo m && m == Scanner)
                        {
                            usesOneRun = true;
                        }
                    }
                }
                catch (Exception e) when (e is ArgumentException or BadImageFormatException or MissingMemberException or TypeLoadException)
                {
                    continue;
                }

                if (usesAppPaths && usesConfigDir && usesOneRun)
                {
                    return;
                }
            }
        }

        foreach (var nested in type.GetNestedTypes(All))
        {
            ScanType(nested, ref usesAppPaths, ref usesConfigDir, ref usesOneRun);
            if (usesAppPaths && usesConfigDir && usesOneRun)
            {
                return;
            }
        }
    }
}
