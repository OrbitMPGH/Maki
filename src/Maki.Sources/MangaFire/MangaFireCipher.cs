using System.IO.Compression;

namespace Maki.Sources.MangaFire;

internal static class MangaFireCipher {
    private const int NonceSize = 12;
    private const int TagSize = 16;
    public static string Decrypt(byte[] body, byte[] key) {
        if (body.Length < NonceSize + TagSize)
            throw new InvalidOperationException($"MangaFire: encrypted response is too short ({body.Length} bytes)");
        var nonce = body.AsSpan(0, NonceSize);
        var tag = body.AsSpan(body.Length - TagSize);
        var cipher = body.AsSpan(NonceSize, body.Length - NonceSize - TagSize);
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, TagSize)) aes.Decrypt(nonce, cipher, tag, plain);
        using var inflate = new DeflateStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var reader = new StreamReader(inflate, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
