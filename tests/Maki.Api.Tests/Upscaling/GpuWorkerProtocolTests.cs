using Maki.Api.Services.Upscaling;

namespace Maki.Api.Tests.Upscaling;

public class GpuWorkerProtocolTests
{
    [Fact]
    public void Gpu_worker_protocol_round_trips_fast_run_and_control_messages()
    {
        var runReq = new GpuWorkerRequest(0, GpuWorkerRequest.Run, "maki-2x", Slot: 3);
        var runJson = GpuWorkerProtocol.SerializeRequest(runReq, 42);
        var parsedRun = GpuWorkerProtocol.DeserializeRequest(runJson);
        Assert.NotNull(parsedRun);
        Assert.Equal((42L, GpuWorkerRequest.Run, "maki-2x", 3), (parsedRun.Id, parsedRun.Op, parsedRun.Model, parsedRun.Slot));

        var okReply = GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(42, true));
        var parsedOk = GpuWorkerProtocol.DeserializeReply(okReply);
        Assert.NotNull(parsedOk);
        Assert.Equal((42L, true, null), (parsedOk.Id, parsedOk.Ok, parsedOk.Error));

        var loadReq = new GpuWorkerRequest(0, GpuWorkerRequest.Load, "maki-2x", "/models/maki-2x.onnx", 280, 280);
        var parsedLoad = GpuWorkerProtocol.DeserializeRequest(GpuWorkerProtocol.SerializeRequest(loadReq, 7));
        Assert.NotNull(parsedLoad);
        Assert.Equal((7L, GpuWorkerRequest.Load, "maki-2x", "/models/maki-2x.onnx", 280, 280),
            (parsedLoad.Id, parsedLoad.Op, parsedLoad.Model, parsedLoad.Path, parsedLoad.Width, parsedLoad.Height));

        var errReply = GpuWorkerProtocol.DeserializeReply(GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(9, false, "boom")));
        Assert.NotNull(errReply);
        Assert.Equal((9L, false, "boom"), (errReply.Id, errReply.Ok, errReply.Error));
    }

    [Fact]
    public void Gpu_worker_protocol_ok_fast_path_accounts_for_every_reply_property()
    {
        // Guard against adding a new GpuWorkerReply property without updating GpuWorkerProtocol.SerializeReply.
        var known = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(GpuWorkerReply.Id),
            nameof(GpuWorkerReply.Ok),
            nameof(GpuWorkerReply.Error),
            nameof(GpuWorkerReply.Ready),
            nameof(GpuWorkerReply.CompileMs),
            nameof(GpuWorkerReply.Compiled),
            nameof(GpuWorkerReply.Streams),
            nameof(GpuWorkerReply.Precision),
            nameof(GpuWorkerReply.OutputWidth),
            nameof(GpuWorkerReply.OutputHeight),
            nameof(GpuWorkerReply.Stats),
        };
        var actual = typeof(GpuWorkerReply).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(known, actual);

        // Verify a non-default value on any optional property bypasses the minimal ok fast path.
        var withCompile = GpuWorkerProtocol.DeserializeReply(GpuWorkerProtocol.SerializeReply(new GpuWorkerReply(5, true, CompileMs: 12, Compiled: true)));
        Assert.NotNull(withCompile);
        Assert.Equal((12L, true), (withCompile.CompileMs, withCompile.Compiled));
    }
}
