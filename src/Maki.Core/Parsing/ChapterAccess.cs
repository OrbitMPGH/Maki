namespace Maki.Core.Parsing;

public enum ChapterAccess { Free, Locked, Preview }

public static partial class ChapterAccessReader
{
    // "(1)" is how some sources list a free sample volume (fullwidth folded before matching).
    [GeneratedRegex(@"^\s*\(\s*[0-9]+\s*\)\s*$")]
    private static partial Regex BareNumberInBrackets();

    // Only trial wording counts; bare 期間限定 marks free runs and bare お試し appears in titles.
    private static bool IsTrial(string label) =>
        label.Contains("お試し版", StringComparison.Ordinal) || label.Contains("無料お試し", StringComparison.Ordinal);

    public static ChapterAccess Of(string? label)
    {
        if (string.IsNullOrEmpty(label)) return ChapterAccess.Free;

        label = label.Normalize(NormalizationForm.FormKC);
        if (label.Contains("(Preview)", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("試し読み", StringComparison.Ordinal) ||
            IsTrial(label) ||
            BareNumberInBrackets().IsMatch(label))
            return ChapterAccess.Preview;

        return label.Contains("\U0001F512") || label.Contains("\U0001F4B4") ? ChapterAccess.Locked : ChapterAccess.Free;
    }
}
