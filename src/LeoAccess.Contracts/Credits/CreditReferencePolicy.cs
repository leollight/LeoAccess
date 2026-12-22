using System.Security.Cryptography;
using System.Text;

namespace LeoAccess.Contracts.Credits;

public static class CreditReferencePolicy
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>
    /// Compact, stable transaction reference. The same seed (original transaction id) is used
    /// for the reversal so both rows remain identifiable as one event.
    /// </summary>
    public static string Create(Guid seed) => Build(SHA256.HashData(seed.ToByteArray()));

    public static string Create(string seed) =>
        Guid.TryParse(seed, out var id)
            ? Create(id)
            : Build(SHA256.HashData(Encoding.UTF8.GetBytes(seed ?? string.Empty)));

    private static string Build(byte[] hash)
    {
        var builder = new StringBuilder("LN", 8);
        for (var i = 0; builder.Length < 8; i++)
            builder.Append(Alphabet[hash[i] % Alphabet.Length]);
        return builder.ToString();
    }
}
