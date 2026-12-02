using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Quality;

namespace Maki.Api.Tests;

public class UpscaleVerdictTests
{
    private static ChapterFile Checked() => new()
    {
        UpscaleFactor = UpscaleDetector.Upscaled, UpscaleCheckedAtUtc = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public void New_bytes_forget_the_verdict()
    {
        var file = Checked();

        file.ForgetUpscaleCheck();

        Assert.Null(file.UpscaleFactor);
        Assert.Null(file.UpscaleCheckedAtUtc);
    }

    [Fact]
    public void Page_conversion_keeps_the_verdict_of_the_copy_as_acquired()
    {
        var file = Checked();

        PageConversionOptions.Apply(file, null, "jpg", "skip", DateTime.UtcNow);

        Assert.Equal(UpscaleDetector.Upscaled, file.UpscaleFactor);
        Assert.NotNull(file.UpscaleCheckedAtUtc);
    }
}
