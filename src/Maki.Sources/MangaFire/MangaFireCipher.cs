using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Maki.Sources.MangaFire;

/// <summary>
/// MangaFire's <c>/api/v2</c> answers marked <c>x-enc: 1</c> carry a 12-byte AES-GCM nonce, the
/// ciphertext and a 16-byte tag; the plaintext is raw-deflated JSON. The key is the one the site's
/// own script imports in the page (<see cref="MangaFireBrowser"/> catches it there).
/// </summary>
internal static class MangaFireCipher
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static string Decrypt(byte[] body, byte[] key)
    {
        if (body.Length < NonceSize + TagSize)
        {
            throw new InvalidOperationException($"MangaFire: encrypted response is too short ({body.Length} bytes)");
        }

        var nonce = body.AsSpan(0, NonceSize);
        var tag = body.AsSpan(body.Length - TagSize);
        var cipher = body.AsSpan(NonceSize, body.Length - NonceSize - TagSize);
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Decrypt(nonce, cipher, tag, plain);
        }

        using var inflate = new DeflateStream(new MemoryStream(plain), CompressionMode.Decompress);
        using var reader = new StreamReader(inflate, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
