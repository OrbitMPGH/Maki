namespace Maki.Core.Quality;

public enum ChapterSpanState { Upgrade, AlreadyMet, Skipped, Missing, Unknown }
public sealed record SpanChapter(decimal Number, int? Volume, ChapterSpanState State, int? ChapterFileId);

public enum SpanOutcome { Ignore, Proposal, AutoGrab }
public sealed record SpanVerdictInput(
    ReleaseSpan Span, bool TitleMatched, bool VolumeMappingKnown, IReadOnlyList<SpanChapter> Chapters, long SizeBytes,
    long AutoGrabMaxBytes, int MissingTolerancePerVolume, bool WholeSeries = false, bool MissingOnlyOk = false);

public sealed record SpanVerdict(
    SpanOutcome Outcome, IReadOnlyList<string> Reasons, int UpgradeCount, int AlreadyMetCount, int SkippedCount, int MissingCount,
    int UnknownCount, IReadOnlyList<int> ReplacedFileIds);

public static class SpanVerdictReasons {
    public const string TitleUncertain = "title_uncertain";
    public const string TitleRelatedSeries = "title_related_series";
    public const string NothingToUpgrade = "nothing_to_upgrade";
    public const string NoSpan = "no_span";
    public const string NoProfile = "no_profile";
    public const string UnknownChapters = "unknown_chapters";
    public const string VolumeSpanUnknown = "volume_span_unknown";
    public const string AddsMissingChapters = "adds_missing_chapters";
    public const string OverBudget = "over_budget";
    public const string WholeSeriesPack = "whole_series_pack";
    public const string LanguageMismatch = "language_mismatch";
    public const string LanguageUnknown = "language_unknown";
    public const string LanguageMixed = "language_mixed";
    public const string TrailingNumber = "trailing_number";
    public const string UpgradesDisabled = "upgrades_disabled";
    public const string MarkersOff = "markers_off";
}

public static class SpanVerdictExtensions {
    public static SpanVerdict AtMostProposal(this SpanVerdict verdict, string reason) => verdict.Outcome switch {
        SpanOutcome.AutoGrab => verdict with { Outcome = SpanOutcome.Proposal, Reasons = [reason] },
        SpanOutcome.Proposal when !verdict.Reasons.Contains(reason) => verdict with { Reasons = [.. verdict.Reasons, reason] },
        _ => verdict
    };
}

public static class SpanVerdicts {
    public static SpanVerdict Evaluate(SpanVerdictInput input) {
        var chapters = input.Chapters;
        int Count(ChapterSpanState state) => chapters.Count(c => c.State == state);
        var upgrade = Count(ChapterSpanState.Upgrade);
        var replaced = chapters.Where(c => c.State == ChapterSpanState.Upgrade && c.ChapterFileId is not null)
            .Select(c => c.ChapterFileId!.Value)
            .Distinct()
            .ToList();
        SpanVerdict Verdict(SpanOutcome outcome, IReadOnlyList<string> reasons) => new(outcome, reasons,
            upgrade, Count(ChapterSpanState.AlreadyMet), Count(ChapterSpanState.Skipped),
            Count(ChapterSpanState.Missing), Count(ChapterSpanState.Unknown), replaced);
        if (!input.TitleMatched) return Verdict(SpanOutcome.Ignore, [SpanVerdictReasons.TitleUncertain]);

        var mappingUnknown = input.MissingOnlyOk && input.Span.Volumes is not null && !input.VolumeMappingKnown;
        if (upgrade == 0 && !(input.MissingOnlyOk && Count(ChapterSpanState.Missing) > 0) && !mappingUnknown)
            return Verdict(SpanOutcome.Ignore, [SpanVerdictReasons.NothingToUpgrade]);
        if (input.Span.IsEmpty && !input.WholeSeries) return Verdict(SpanOutcome.Ignore, [SpanVerdictReasons.NoSpan]);

        List<string> reasons = [];
        if (input.WholeSeries) reasons.Add(SpanVerdictReasons.WholeSeriesPack);
        if (chapters.Any(c => c.State == ChapterSpanState.Unknown)) reasons.Add(SpanVerdictReasons.UnknownChapters);
        if (input.Span.Volumes is not null && !input.VolumeMappingKnown) reasons.Add(SpanVerdictReasons.VolumeSpanUnknown);
        if (AddsMissingChapters(input)) reasons.Add(SpanVerdictReasons.AddsMissingChapters);

        if (input.SizeBytes <= 0 || input.SizeBytes > input.AutoGrabMaxBytes) reasons.Add(SpanVerdictReasons.OverBudget);
        return reasons.Count > 0 ? Verdict(SpanOutcome.Proposal, reasons) : Verdict(SpanOutcome.AutoGrab, []);
    }

    static bool AddsMissingChapters(SpanVerdictInput input) {
        var volumes = input.Span.Volumes;
        Dictionary<int, int> perVolume = [];
        foreach (var chapter in input.Chapters.Where(c => c.State == ChapterSpanState.Missing)) {
            if (input.Span.ChapterSegments.Any(s => chapter.Number >= s.Start && chapter.Number <= s.End)) return true;
            if (chapter.Volume is not { } volume || volumes is null || volume < volumes.Start || volume > volumes.End)
                return true;
            perVolume[volume] = perVolume.GetValueOrDefault(volume) + 1;
            if (perVolume[volume] > input.MissingTolerancePerVolume) return true;
        }
        return false;
    }
}
