using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class OnnxTileModelTests
{
    [Fact]
    public void Onnx_cached_binding_reuses_same_shape_rebinds_on_shape_change_disposes_on_cancel_and_defers_model_dispose()
    {
        var path = Path.Combine(Path.GetDirectoryName(UpscaleFixture.IdentityModelPath)!, "identity-2x-crop12.onnx");
        var model = OnnxTileModel.Load(path, "input");
        try
        {
            object? firstBinding;
            using (var p1 = model.Prepare(120, 120, 2, workers: 1))
            using (var b1 = (PinnedTileBuffers)p1.CreateBuffers(model, 120, 120, 2, 2))
            using (var r1 = p1.CreateRunner(b1, CancellationToken.None))
            {
                firstBinding = b1.Backing.RunnerState;
                Assert.NotNull(firstBinding);
                r1.Run(CancellationToken.None);
            }

            // Same shape reuses the exact cached OrtIoBinding instance.
            using (var p2 = model.Prepare(120, 120, 2, workers: 1))
            using (var b2 = (PinnedTileBuffers)p2.CreateBuffers(model, 120, 120, 2, 2))
            using (var r2 = p2.CreateRunner(b2, CancellationToken.None))
            {
                Assert.Same(firstBinding, b2.Backing.RunnerState);
                r2.Run(CancellationToken.None);
            }

            // Shape change replaces the cached binding with a new one.
            object? reshapedBinding;
            using (var p3 = model.Prepare(96, 96, 2, workers: 1))
            using (var b3 = (PinnedTileBuffers)p3.CreateBuffers(model, 96, 96, 2, 2))
            using (var r3 = p3.CreateRunner(b3, CancellationToken.None))
            {
                reshapedBinding = b3.Backing.RunnerState;
                Assert.NotNull(reshapedBinding);
                Assert.NotSame(firstBinding, reshapedBinding);
                r3.Run(CancellationToken.None);
            }

            // Cancellation marks the cached binding terminated and clears it on runner dispose.
            using (var cts = new CancellationTokenSource())
            using (var p4 = model.Prepare(96, 96, 2, workers: 1))
            using (var b4 = (PinnedTileBuffers)p4.CreateBuffers(model, 96, 96, 2, 2))
            {
                using (var r4 = p4.CreateRunner(b4, cts.Token))
                {
                    Assert.Same(reshapedBinding, b4.Backing.RunnerState);
                    cts.Cancel();
                }

                Assert.Null(b4.Backing.RunnerState);
            }

            // Disposing the model while a page is still active defers ORT session disposal until the page releases.
            var activePage = model.Prepare(120, 120, 2, workers: 1);
            var activeBuffers = (PinnedTileBuffers)activePage.CreateBuffers(model, 120, 120, 2, 2);
            var activeRunner = activePage.CreateRunner(activeBuffers, CancellationToken.None);
            model.Dispose();
            activeRunner.Run(CancellationToken.None);
            activeRunner.Dispose();
            activeBuffers.Dispose();
            activePage.Dispose();

            Assert.Throws<ObjectDisposedException>(() => model.Prepare(120, 120, 2, workers: 1));
        }
        finally
        {
            model.Dispose();
        }
    }
}
