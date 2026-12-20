namespace Maki.Core.Recommendations;

public static class KeyPart {
    public static string Of(string? value) => $"{value?.Length ?? 0}:{value}";
    public static string List(IEnumerable<string>? values) => string.Join('.', (values ?? []).Select(Of));
}
