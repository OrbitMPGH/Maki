namespace Maki.Core.Opds;

public static class OpdsProgressPolicy {
    public static bool? CompletionFor(bool hasProgressRow, int page, int pageCount) =>
        !hasProgressRow && page >= pageCount - 1 ? false : null;
}
