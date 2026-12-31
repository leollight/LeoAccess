using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Application-level encryption for sensitive data at rest (keystrokes, camera payloads).
/// Uses the ASP.NET Data Protection key ring; values written before this feature are still
/// readable (no prefix/magic header) and are re-encrypted on the next update.
/// </summary>
public sealed class AtRestProtector
{
    private const string StringPrefix = "LAP1:";
    private static readonly byte[] ByteMagic = { (byte)'L', (byte)'A', (byte)'P', (byte)'1' };

    private readonly IDataProtector _protector;
    private readonly ILogger<AtRestProtector>? _logger;

    public AtRestProtector(
        IDataProtectionProvider provider,
        ILogger<AtRestProtector>? logger = null)
    {
        _protector = provider.CreateProtector("LeoAccess.AtRest.v1");
        _logger = logger;
    }

    public string ProtectString(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        return StringPrefix + _protector.Protect(value);
    }

    public string? UnprotectString(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        if (!value.StartsWith(StringPrefix, StringComparison.Ordinal))
            return value;

        try
        {
            return _protector.Unprotect(value[StringPrefix.Length..]);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "At-rest protected string could not be decrypted; returning a placeholder.");
            return "[unreadable]";
        }
    }

    public byte[]? ProtectBytes(byte[]? value)
    {
        if (value is null || value.Length == 0)
            return value;

        var protectedBytes = _protector.Protect(value);
        var result = new byte[ByteMagic.Length + protectedBytes.Length];
        ByteMagic.CopyTo(result, 0);
        protectedBytes.CopyTo(result, ByteMagic.Length);
        return result;
    }

    public byte[]? UnprotectBytes(byte[]? value)
    {
        if (value is null || value.Length <= ByteMagic.Length)
            return value;

        for (var i = 0; i < ByteMagic.Length; i++)
        {
            if (value[i] != ByteMagic[i])
                return value; // Legacy plaintext payload.
        }

        try
        {
            return _protector.Unprotect(value[ByteMagic.Length..]);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "At-rest protected byte payload could not be decrypted; returning an empty payload.");
            return Array.Empty<byte>();
        }
    }
}
