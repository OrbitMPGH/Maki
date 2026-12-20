namespace Maki.Api.Tests;
public class MemoryDiagnosticsTests {
    [Fact] public void The_gc_settings_report_what_the_runtime_resolved() {
        var settings = JsonSerializer.SerializeToElement(MemoryDiagnostics.GcSettings()); var budget = settings.GetProperty("gen0MaxBudgetBytes"); Assert.Equal(JsonValueKind.Number, budget.ValueKind);
        Assert.Equal(Convert.ToInt64(GC.GetConfigurationVariables()["GCGen0MaxBudget"]), budget.GetInt64());
    }
    [Fact] public void The_shipped_runtime_config_caps_the_gen0_budget() {
        var path = Path.Combine(AppContext.BaseDirectory, "Maki.Api.runtimeconfig.json");
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var properties = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties"); Assert.Equal(6 * 1024 * 1024, properties.GetProperty("System.GC.Gen0MaxBudget").GetInt64());
    }
}
