namespace Maki.Metadata.Embedding;

internal static class SohPools {
    static ArrayPool<float> _floats = CreateFloats();
    static ArrayPool<double> _doubles = CreateDoubles();
    static ArrayPool<int> _ints = CreateInts();
    static ArrayPool<short> _shorts = CreateShorts();
    public static ArrayPool<float> Floats => Volatile.Read(ref _floats);
    public static ArrayPool<double> Doubles => Volatile.Read(ref _doubles);
    public static ArrayPool<int> Ints => Volatile.Read(ref _ints);
    public static ArrayPool<short> Shorts => Volatile.Read(ref _shorts);
    public static void Reset() {
        Volatile.Write(ref _floats, CreateFloats());
        Volatile.Write(ref _doubles, CreateDoubles());
        Volatile.Write(ref _ints, CreateInts());
        Volatile.Write(ref _shorts, CreateShorts());
    }

    static ArrayPool<float> CreateFloats() => ArrayPool<float>.Create(maxArrayLength: 8192, maxArraysPerBucket: 16);
    static ArrayPool<double> CreateDoubles() => ArrayPool<double>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);
    static ArrayPool<int> CreateInts() => ArrayPool<int>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);

    static ArrayPool<short> CreateShorts() => ArrayPool<short>.Create(maxArrayLength: 32768, maxArraysPerBucket: 4);
}
