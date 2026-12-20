namespace Maki.Core.Entities;

public class ConnectionTestResult {
    public string Key { get; set; } = "";
    public bool Ok { get; set; }
    public string? MessageKey { get; set; }
    public string? ParamsJson { get; set; }
    public string Fingerprint { get; set; } = "";
    public DateTime TestedAt { get; set; }
}
