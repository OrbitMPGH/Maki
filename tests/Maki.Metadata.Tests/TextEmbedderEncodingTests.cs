using Microsoft.ML.Tokenizers;
namespace Maki.Metadata.Tests;
public class TextEmbedderEncodingTests {
    private const int Cls = 101;
    private const int Sep = 102;
    private static string WriteVocab() {
        var path = Combine(GetTempPath(), $"maki-vocab-{Guid.NewGuid():N}.txt");
        var lines = new List<string> { "[PAD]" };
        while (lines.Count < 100) {
            lines.Add($"[unused{lines.Count}]");
        }
        lines.Add("[UNK]");
        lines.Add("[CLS]");
        lines.Add("[SEP]");
        lines.Add("[MASK]");
        lines.AddRange(["boxing", "manga", "under", "##dog"]);
        File.WriteAllLines(path, lines);
        return path;
    }
    [Fact] public void WordPieceEncodingKeepsTheClsAndSepSentinels() {
        var path = WriteVocab();
        try { var tokenizer = BertTokenizer.Create(path); var ids = TextEmbedder.Encode(tokenizer, "boxing manga"); Equal(Cls, ids[0]); Equal(Sep, ids[^1]); }
        finally { File.Delete(path); }
    }
    [Fact] public void TheBaseTypedCallDropsThemWhichIsWhyEncodeCastsFirst() {
        var path = WriteVocab();
        try { var tokenizer = BertTokenizer.Create(path); var viaBase = ((Tokenizer)tokenizer).EncodeToIds("boxing manga"); DoesNotContain(Cls, viaBase); DoesNotContain(Sep, viaBase); Equal(viaBase.Count + 2, TextEmbedder.Encode(tokenizer, "boxing manga").Count); }
        finally { File.Delete(path); }
    }
}
