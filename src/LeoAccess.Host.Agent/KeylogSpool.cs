using System.IO;
using System.Text;
using System.Text.Json;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Durable newline-delimited buffer for login-activity records. It lets the Host keep
/// auditing logins while the backend/controller is unreachable and transmit the backlog
/// immediately after the next successful connection or Agent restart.
/// </summary>
internal sealed class KeylogSpool
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string? _path;

    public KeylogSpool(string? path)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    }

    public List<KeylogEntryDto> Load()
    {
        var entries = new List<KeylogEntryDto>();
        if (_path is null || !File.Exists(_path))
            return entries;

        try
        {
            using var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    var entry = JsonSerializer.Deserialize<KeylogEntryDto>(line, Json);
                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.Text))
                        entries.Add(entry);
                }
                catch
                {
                    // Ignore a torn/partial final line; every other record remains usable.
                }
            }
        }
        catch
        {
            // A locked/corrupt spool must never stop live capture.
        }

        return entries;
    }

    public void Save(IReadOnlyList<KeylogEntryDto> entries)
    {
        if (_path is null)
            return;

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        if (entries.Count == 0)
        {
            try
            {
                if (File.Exists(_path))
                    File.Delete(_path);
            }
            catch
            {
            }
            return;
        }

        var builder = new StringBuilder(Math.Min(entries.Count * 192, 4 * 1024 * 1024));
        foreach (var entry in entries)
        {
            builder.Append(JsonSerializer.Serialize(entry, Json));
            builder.Append('\n');
        }

        var temp = _path + ".tmp";
        File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
        File.Move(temp, _path, overwrite: true);
    }
}
