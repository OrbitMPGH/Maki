namespace Maki.Sources.Tests;
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BaseUrlOverrideCollection { public const string Name = "base-url-override"; }
internal sealed class BaseUrlOverride : IDisposable {
    private readonly string _variable;
    private readonly string? _prior;
    public BaseUrlOverride(string variable, string value) { _variable = variable; _prior = Environment.GetEnvironmentVariable(variable); Environment.SetEnvironmentVariable(variable, value); }
    public void Dispose() => Environment.SetEnvironmentVariable(_variable, _prior);
}
