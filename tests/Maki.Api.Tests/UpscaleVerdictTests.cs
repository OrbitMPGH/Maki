namespace Maki.Api.Tests;
public class UpscaleVerdictTests {
    private static ChapterFile Checked() => new() { UpscaleFactor = UpscaleDetector.Upscaled, UpscaleCheckedAtUtc = Utc(2026, 11, 1) };
    [Fact] public void New_bytes_forget_the_verdict() { var file = Checked(); file.ForgetUpscaleCheck(); Null(file.UpscaleFactor); Null(file.UpscaleCheckedAtUtc); }
    [Fact] public void Page_conversion_keeps_the_verdict_of_the_copy_as_acquired() { var file = Checked(); PageConversionOptions.Apply(file, null, "jpg", "skip", DateTime.UtcNow); Equal(UpscaleDetector.Upscaled, file.UpscaleFactor); NotNull(file.UpscaleCheckedAtUtc); }
}
