namespace Maki.Metadata.Catalogue;

public readonly record struct CreditTerm(CreditRole Roles, string Name);

public sealed record CatalogueQuery(string FreeText, IReadOnlyList<CreditTerm> Credits) {
    public static readonly CatalogueQuery Empty = new("", []);
    static readonly (string Keyword, CreditRole Roles)[] Keywords =
    [
        ("author", CreditRole.Author), ("artist", CreditRole.Artist), ("studio", CreditRole.Publisher),
        ("publisher", CreditRole.Publisher), ("by", CreditRole.Creator)];
    public bool HasCredits => Credits.Count > 0;
    public bool HasFreeText => FreeText.Length > 0;
    public static CatalogueQuery Parse(string? query) {
        var text = query?.Trim() ?? "";
        if (text.Length == 0) return Empty;

        if (!text.Contains(':', Ordinal)) return new CatalogueQuery(text, []);
        var free = new StringBuilder(text.Length);
        List<CreditTerm> credits = [];
        var i = 0;
        while (i < text.Length) {
            if ((i == 0 || char.IsWhiteSpace(text[i - 1])) && TryReadKeyword(text, i, out var roles, out var valueAt)) {
                var end = ReadValue(text, valueAt, out var value);
                if (value.Length > 0) credits.Add(new CreditTerm(roles, value));
                i = end;
                continue;
            }
            free.Append(text[i]);
            i++;
        }
        return new CatalogueQuery(Collapse(free), credits);
    }

    static bool TryReadKeyword(string text, int at, out CreditRole roles, out int valueAt) {
        foreach (var (keyword, keywordRoles) in Keywords) {
            var span = text.AsSpan(at);
            if (span.Length > keyword.Length &&
                span[..keyword.Length].Equals(keyword, OrdinalIgnoreCase) &&
                span[keyword.Length] == ':') {
                roles = keywordRoles;
                valueAt = at + keyword.Length + 1;
                return true;
            }
        }
        roles = CreditRole.None;
        valueAt = at;
        return false;
    }

    static int ReadValue(string text, int at, out string value) {
        if (at < text.Length && text[at] == '"') {
            var close = text.IndexOf('"', at + 1);
            if (close < 0) {

                value = text[(at + 1)..].Trim();
                return text.Length;
            }
            value = text[(at + 1)..close].Trim();
            return close + 1;
        }

        var end = at;
        var i = at;
        while (i < text.Length) {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length || TryReadKeyword(text, i, out _, out _)) break;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            end = i;
        }
        value = text[at..end].Trim();
        return end;
    }

    static string Collapse(StringBuilder builder) {
        var result = new StringBuilder(builder.Length);
        var pendingSpace = false;
        for (var i = 0; i < builder.Length; i++) {
            if (char.IsWhiteSpace(builder[i])) {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace) {
                result.Append(' ');
                pendingSpace = false;
            }
            result.Append(builder[i]);
        }
        return result.ToString();
    }
}
