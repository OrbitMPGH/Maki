using Maki.Core.Images;
namespace Maki.Api.Tests;
public sealed class JpegXlFactAttribute : FactAttribute {
    public JpegXlFactAttribute() {
        if (JpegXlTests.Skipped) { Skip = "libjxl is not installed beside the tests"; }
    }
}
public sealed class JpegXlTheoryAttribute : TheoryAttribute {
    public JpegXlTheoryAttribute() {
        if (JpegXlTests.Skipped) { Skip = "libjxl is not installed beside the tests"; }
    }
}
internal static class JpegXlTests { public static bool Skipped => !JpegXl.IsAvailable && Environment.GetEnvironmentVariable("MAKI_REQUIRE_LIBJXL") != "1"; }
