namespace Maki.Metadata.Embedding;

internal sealed class MappedEmbeddingModel(string sourcePath)
{
    private const int Format = 1;
    private const string TempSuffix = ".tmp";
    public string SourcePath { get; } = sourcePath;

    public string GraphPath { get; } = Path.Combine(
        Path.GetDirectoryName(sourcePath) ?? ".", Path.GetFileNameWithoutExtension(sourcePath) + ".mapped.onnx");

    public string DataPath => GraphPath + "_data";
    public string StampPath => GraphPath + ".stamp";

    public bool IsCurrent()
    {
        try
        {
            if (!File.Exists(StampPath) || !File.Exists(SourcePath) || !File.Exists(GraphPath) || !File.Exists(DataPath))
                return false;

            var stamp = Stamp(SourceIdentity(), new FileInfo(GraphPath).Length, new FileInfo(DataPath).Length);
            return string.Equals(File.ReadAllText(StampPath).Trim(), stamp, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private (long Length, long WriteTicks) SourceIdentity()
    {
        var source = new FileInfo(SourcePath);
        return (source.Length, source.LastWriteTimeUtc.Ticks);
    }

    private static string Stamp((long Length, long WriteTicks) source, long graphLength, long dataLength) =>
        string.Join(' ', new[] { Format, source.Length, source.WriteTicks, graphLength, dataLength }
            .Select(v => v.ToString(CultureInfo.InvariantCulture)));

    public void Build()
    {
        var graphTemp = GraphPath + TempSuffix;
        var dataTemp = DataPath + TempSuffix;
        var stampTemp = StampPath + TempSuffix;
        try
        {
            var identity = SourceIdentity();
            using (var source = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024))
            using (var graph = new FileStream(graphTemp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            using (var data = new FileStream(dataTemp, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            {
                OnnxExternalData.Rewrite(source, graph, data, Path.GetFileName(DataPath));
                graph.Flush(flushToDisk: true);
                data.Flush(flushToDisk: true);
            }

            if (SourceIdentity() != identity) throw new IOException("The model changed while it was being converted");
            var graphLength = new FileInfo(graphTemp).Length;
            var dataLength = new FileInfo(dataTemp).Length;
            File.Delete(StampPath);
            File.Move(dataTemp, DataPath, overwrite: true);
            File.Move(graphTemp, GraphPath, overwrite: true);
            using (var stamp = new FileStream(stampTemp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stamp))
            {
                writer.Write(Stamp(identity, graphLength, dataLength));
                writer.Flush();
                stamp.Flush(flushToDisk: true);
            }

            File.Move(stampTemp, StampPath, overwrite: true);
        }
        catch
        {
            TryDelete(graphTemp);
            TryDelete(dataTemp);
            TryDelete(stampTemp);
            throw;
        }
        finally
        {
            // Read once and written once; the next load maps the weights back in as it needs them.
            PageCache.DropAfterScan(SourcePath);
            PageCache.DropAfterScan(DataPath);
        }
    }

    public void Delete()
    {
        TryDelete(StampPath);
        TryDelete(GraphPath);
        TryDelete(DataPath);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
