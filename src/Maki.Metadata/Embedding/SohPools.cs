using System.Buffers;

namespace Maki.Metadata.Embedding;

/// <summary>Bounded pools for small-object-heap scan chunks (strictly under the 85 KB LOH threshold).</summary>
internal static class SohPools
{
    private static ArrayPool<float> _floats = CreateFloats();
    private static ArrayPool<double> _doubles = CreateDoubles();
    private static ArrayPool<int> _ints = CreateInts();
    private static ArrayPool<short> _shorts = CreateShorts();

    public static ArrayPool<float> Floats => Volatile.Read(ref _floats);

    public static ArrayPool<double> Doubles => Volatile.Read(ref _doubles);

    public static ArrayPool<int> Ints => Volatile.Read(ref _ints);

    public static ArrayPool<short> Shorts => Volatile.Read(ref _shorts);

    public static void Reset()
    {
        Volatile.Write(ref _floats, CreateFloats());
        Volatile.Write(ref _doubles, CreateDoubles());
        Volatile.Write(ref _ints, CreateInts());
        Volatile.Write(ref _shorts, CreateShorts());
    }

    private static ArrayPool<float> CreateFloats() => ArrayPool<float>.Create(maxArrayLength: 8192, maxArraysPerBucket: 16);

    private static ArrayPool<double> CreateDoubles() => ArrayPool<double>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);

    private static ArrayPool<int> CreateInts() => ArrayPool<int>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);

    // 32,768 shorts = 64 KB (< 85 KB LOH threshold), bounded to 4 buffers per bucket.
    private static ArrayPool<short> CreateShorts() => ArrayPool<short>.Create(maxArrayLength: 32768, maxArraysPerBucket: 4);
}
