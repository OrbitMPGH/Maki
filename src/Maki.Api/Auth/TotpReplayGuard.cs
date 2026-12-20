using System.Buffers.Binary;

namespace Maki.Api.Auth;

public static class TotpReplayGuard {
    private const string TokenProvider = "Maki";
    private const string TokenName = "TotpLastStep";
    private const int StepSeconds = 30;
    private const int Window = 2;
    public static async Task<bool> IsReplayAsync(UserManager<MakiUser> users, MakiUser user, string code) {
        var step = await StepOfAsync(users, user, code);
        return step is { } s && await LastStepAsync(users, user) is { } last && s <= last;
    }

    public static async Task RecordAsync(UserManager<MakiUser> users, MakiUser user, string code) {
        if (await StepOfAsync(users, user, code) is { } step
            && (await LastStepAsync(users, user) is not { } last || step > last))
            await users.SetAuthenticationTokenAsync(user, TokenProvider, TokenName, step.ToString(CultureInfo.InvariantCulture));
    }

    public static Task ClearAsync(UserManager<MakiUser> users, MakiUser user) =>
        users.RemoveAuthenticationTokenAsync(user, TokenProvider, TokenName);
    private static async Task<long?> LastStepAsync(UserManager<MakiUser> users, MakiUser user) =>
        long.TryParse(await users.GetAuthenticationTokenAsync(user, TokenProvider, TokenName),
            NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : null;
    private static async Task<long?> StepOfAsync(UserManager<MakiUser> users, MakiUser user, string code) {
        var key = await users.GetAuthenticatorKeyAsync(user);
        return string.IsNullOrEmpty(key) ? null : MatchStep(key, code, DateTimeOffset.UtcNow);
    }

    public static long? MatchStep(string base32Key, string code, DateTimeOffset now) {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit) || Base32Decode(base32Key) is not { } key) return null;
        var current = now.ToUnixTimeSeconds() / StepSeconds;
        for (var offset = Window; offset >= -Window; offset--)
            if (CodeFor(key, current + offset) == code) return current + offset;
        return null;
    }

    public static string CodeFor(byte[] key, long step) {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(key, counter, hash);
        var offset = hash[^1] & 0x0F;
        var binary = BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7FFFFFFF;
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    public static byte[]? Base32Decode(string value) {
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var c in value.TrimEnd('=').ToUpperInvariant()) {
            var digit = c switch {
                >= 'A' and <= 'Z' => c - 'A',
                >= '2' and <= '7' => c - '2' + 26,
                _ => -1
            };
            if (digit < 0) return null;
            buffer = (buffer << 5) | digit;
            bits += 5;
            if (bits >= 8) {
                bits -= 8;
                bytes.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        return bytes.ToArray();
    }
}
