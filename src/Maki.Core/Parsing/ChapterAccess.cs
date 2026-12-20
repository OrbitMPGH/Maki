namespace Maki.Core.Parsing;

public enum ChapterAccess { Free, Locked, Preview }
public static partial class ChapterAccessReader {

    [GeneratedRegex(@"^\s*\(\s*[0-9]+\s*\)\s*$")]
    private static partial Regex BareNumberInBrackets();

    static bool IsTrial(string label) =>
        label.Contains("お試し版", Ordinal) || label.Contains("無料お試し", Ordinal);
    public static ChapterAccess Of(string? label) {
        if (Empty(label)) return ChapterAccess.Free;
        label = label.Normalize(NormalizationForm.FormKC);
        if (label.Contains("(Preview)", OrdinalIgnoreCase) ||
            label.Contains("試し読み", Ordinal) ||
            IsTrial(label) ||
            BareNumberInBrackets().IsMatch(label))
            return ChapterAccess.Preview;
        return label.Contains("\U0001F512") || label.Contains("\U0001F4B4") ? ChapterAccess.Locked : ChapterAccess.Free;
    }
}
