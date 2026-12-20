namespace Maki.Api.Auth;

public static class ApiKeyCrypto {
    public const int PrefixLength = 8;
    public static string Generate() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public static string Prefix(string key) => key.Length <= PrefixLength ? key : key[..PrefixLength];
}
