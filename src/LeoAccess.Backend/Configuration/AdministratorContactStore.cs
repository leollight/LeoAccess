using System.Net.Mail;
using System.Text.Json;
using LeoAccess.Contracts.Configuration;

namespace LeoAccess.Backend.Configuration;

/// <summary>
/// Persists the administrator contact details used by Email Admin / WhatsApp actions.
/// Stored outside the database so the values can be changed without a schema migration.
/// </summary>
public sealed class AdministratorContactStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly object _sync = new();

    public AdministratorContactStore(IHostEnvironment environment, IConfiguration configuration)
    {
        _environment = environment;
        _configuration = configuration;
    }

    public AdministratorContactDto Get()
    {
        var path = GetPath();
        try
        {
            if (File.Exists(path))
            {
                var stored = JsonSerializer.Deserialize<AdministratorContactDto>(File.ReadAllText(path), JsonOptions);
                if (stored is not null)
                    return Normalize(stored);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall through to configured defaults.
        }

        return Normalize(new AdministratorContactDto(
            _configuration["Branding:SupportEmail"] ?? "Leoaccess.online@gmail.com",
            _configuration["Branding:SupportWhatsApp"] ?? string.Empty));
    }

    public AdministratorContactDto Save(AdministratorContactDto contact)
    {
        var normalized = Normalize(contact);
        lock (_sync)
        {
            var path = GetPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(normalized, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        return normalized;
    }

    private static AdministratorContactDto Normalize(AdministratorContactDto contact)
    {
        var email = (contact.Email ?? string.Empty).Trim();
        if (email.Length > 254 || !IsValidEmail(email))
            email = "Leoaccess.online@gmail.com";

        var whatsapp = (contact.WhatsAppNumber ?? string.Empty).Trim();
        var digits = new string(whatsapp.Where(char.IsDigit).ToArray());
        if (digits.Length < 7 || digits.Length > 15)
            whatsapp = string.Empty;
        else
            whatsapp = (whatsapp.StartsWith('+') ? "+" : string.Empty) + digits;

        return new AdministratorContactDto(email, whatsapp);
    }

    private static bool IsValidEmail(string value)
    {
        try
        {
            var address = new MailAddress(value);
            return string.Equals(address.Address, value, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string GetPath() =>
        Path.Combine(_environment.ContentRootPath, "App_Data", "administrator-contact.json");
}
