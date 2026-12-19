using Microsoft.ML.OnnxRuntime;

namespace Maki.Metadata.Embedding;

public static class OnnxMemoryOptions
{
    public static SessionOptions Create(int intraOpThreads, bool fixedShapes)
    {
        var options = new SessionOptions
        {
            EnableCpuMemArena = false,
            EnableMemoryPattern = fixedShapes,
            IntraOpNumThreads = intraOpThreads,
            InterOpNumThreads = 1,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.use_device_allocator_for_initializers", "1");
        return options;
    }
}
