using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Maki.Sources.Common;

/// <summary>
/// The computation some sites ask of every browser before they answer: the first number whose SHA-256,
/// after a text the site chose, starts with a number of zero bits. The site chooses how many, so the work
/// is capped.
/// </summary>
internal static class ProofOfWork
{
    /// <summary>16 million hashes on average. The sites that use this ask for 16 bits, 65 thousand.</summary>
    internal const int MaxBits = 24;

    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(30);

    public static Task<long> SolveAsync(string prefix, int zeroBits, CancellationToken ct) =>
        zeroBits is < 1 or > MaxBits
            ? throw new InvalidOperationException($"The site asks for a proof of work of {zeroBits} bits, outside the 1 to {MaxBits} Maki computes.")
            : Task.Run(() => Solve(prefix, zeroBits, ct), ct);

    private static long Solve(string prefix, int zeroBits, CancellationToken ct)
    {
        var start = Encoding.UTF8.GetByteCount(prefix);
        var input = new byte[start + 20];
        Encoding.UTF8.GetBytes(prefix, input);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        var clock = Stopwatch.StartNew();
        for (var nonce = 0L; ; nonce++)
        {
            if (nonce % 4096 == 0)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > MaxTime)
                {
                    throw new InvalidOperationException($"No proof of work of {zeroBits} bits found in {MaxTime.TotalSeconds:0} seconds.");
                }
            }

            nonce.TryFormat(input.AsSpan(start), out var digits, provider: CultureInfo.InvariantCulture);
            SHA256.HashData(input.AsSpan(0, start + digits), hash);
            if (BinaryPrimitives.ReadUInt32BigEndian(hash) >> (32 - zeroBits) == 0)
            {
                return nonce;
            }
        }
    }
}
