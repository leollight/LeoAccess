using System.IO;
using System.Text.Json;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Controller.Services;

/// <summary>
/// A Host identity as it exists in local storage: the device id used when the file or
/// key-log record was written and the name shown at that time.
/// </summary>
public sealed record HostStorageIdentity(Guid HostId, string HostName, DateTimeOffset LastSeenAt);

/// <summary>
/// One physical Host. All historical device ids and display names that belong to the
/// same machine resolve to this record.
/// </summary>
public sealed record CanonicalHostIdentity(Guid HostId, string HostName);

/// <summary>
/// Collapses the historical device rows, renamed Hosts and legacy local folders that can
/// otherwise appear as several computers in the Files host picker.
///
/// Matching order:
/// 1. The Host hardware id (re-enrolments and fresh installs create new device ids).
/// 2. A stable local Host id (renames keep the id but change the name).
/// 3. A unique display name when an older build stored files without a Host id.
///
/// The alias map is persisted under LocalAppData so it still works while the backend or
/// the Host is offline and the device list has not been refreshed yet.
/// </summary>
public sealed class HostIdentityRegistry
{
    private const string UnknownHostName = "Unknown Host";

    private readonly object _sync = new();
    private readonly Dictionary<Guid, CanonicalHostIdentity> _byId = new();
    private readonly Dictionary<string, CanonicalHostIdentity> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<CanonicalHostIdentity, HashSet<string>> _namesByCanonical = new();
    private readonly string? _path;

    public HostIdentityRegistry(string? path = null)
    {
        _path = ResolvePath(path);
        Load();
    }

    /// <summary>Every distinct physical Host currently known to the picker.</summary>
    public IReadOnlyList<CanonicalHostIdentity> Identities
    {
        get
        {
            lock (_sync)
                return _byId.Values.Distinct().OrderBy(host => host.HostName, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>
    /// Rebuilds the alias map from the latest server device list and the local gallery/keylog
    /// Host identities. Safe to call after every device refresh.
    /// </summary>
    public void Refresh(
        IEnumerable<DeviceDto>? devices,
        IEnumerable<HostStorageIdentity>? localRecords)
    {
        var deviceList = devices?.ToList() ?? [];
        var locals = localRecords?.ToList() ?? [];
        var serverNames = deviceList
            .Select(device => NormalizeName(device.DisplayName))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var serverDeviceIds = deviceList.Select(device => device.Id).ToHashSet();

        lock (_sync)
        {
            if (deviceList.Count == 0)
            {
                // The Controller starts (and can run signed out) before the device list is
                // available. Keep the persisted aliases instead of letting local-only names
                // replace a correct server mapping with an old folder alias.
                foreach (var group in locals
                             .Where(record => !string.IsNullOrWhiteSpace(record.HostName))
                             .GroupBy(LocalIdentityKey, StringComparer.OrdinalIgnoreCase))
                {
                    var latest = group.OrderByDescending(record => record.LastSeenAt).First();
                    if (ResolveUnlocked(latest.HostId, latest.HostName) is not null)
                        continue;

                    Register(
                        new CanonicalHostIdentity(latest.HostId, latest.HostName.Trim()),
                        group.Select(record => record.HostId),
                        group.Select(record => record.HostName));
                }

                Save();
                return;
            }

            // A device re-enrolment creates a new DeviceId but keeps the machine hardware id.
            // Prefer the approved, non-revoked, most recently active row as the canonical row.
            foreach (var group in deviceList.GroupBy(DeviceIdentityKey, StringComparer.OrdinalIgnoreCase))
            {
                var canonicalDevice = PickCanonicalDevice(group);
                if (canonicalDevice is not null)
                {
                    RegisterGroup(
                        new CanonicalHostIdentity(canonicalDevice.Id, canonicalDevice.DisplayName),
                        group);
                }
            }

            // Local records use a stable Host id across renames, but older builds also created
            // one folder per name. Collapse each local id to its canonical device by hardware
            // id or, when the backend row is gone, by a unique display-name match.
            foreach (var group in locals
                         .Where(record => !string.IsNullOrWhiteSpace(record.HostName)
                             && !string.Equals(record.HostName, UnknownHostName, StringComparison.OrdinalIgnoreCase))
                         .GroupBy(LocalIdentityKey, StringComparer.OrdinalIgnoreCase))
            {
                var records = group.OrderByDescending(record => record.LastSeenAt).ToList();
                var mapped = records
                    .Select(record =>
                    {
                        var name = NormalizeName(record.HostName);
                        if (name is not null
                            && serverNames.Contains(name)
                            && _byName.TryGetValue(name, out var byServerName))
                        {
                            return (Record: record, Identity: (CanonicalHostIdentity?)byServerName);
                        }

                        // A renamed DeviceId keeps its server row; use the current name even
                        // when the local record still carries the previous display name.
                        if (record.HostId != Guid.Empty
                            && serverDeviceIds.Contains(record.HostId)
                            && _byId.TryGetValue(record.HostId, out var byDeviceId))
                        {
                            return (Record: record, Identity: (CanonicalHostIdentity?)byDeviceId);
                        }

                        return (Record: record, Identity: serverNames.Count == 0
                            ? ResolveUnlocked(record.HostId, record.HostName)
                            : null);
                    })
                    .Where(pair => pair.Identity is not null)
                    .Select(pair => (pair.Record, Identity: pair.Identity!))
                    .ToList();

                CanonicalHostIdentity canonical;
                if (mapped.Count > 0)
                {
                    // One local HostId can contain files written under several historical
                    // names. When more than one of those names belongs to a current server
                    // device, pick the one with the most records (then the most recent),
                    // rather than letting an old alias capture the whole folder.
                    canonical = mapped
                        .GroupBy(pair => pair.Identity)
                        .OrderByDescending(group => group.Count())
                        .ThenByDescending(group => group.Max(pair => pair.Record.LastSeenAt))
                        .Select(group => group.Key)
                        .First();
                }
                else
                {
                    var latest = records[0];
                    canonical = new CanonicalHostIdentity(
                        latest.HostId,
                        latest.HostName.Trim());
                }

                Register(canonical, records.Select(record => record.HostId), records.Select(record => record.HostName));
            }

            Save();
        }
    }

    /// <summary>
    /// Resolves a Host id/name pair to the single identity shown in the UI.
    /// A missing mapping is registered as its own identity, which keeps unknown/offline
    /// Hosts usable instead of hiding their files.
    /// </summary>
    public CanonicalHostIdentity Resolve(Guid hostId, string? hostName)
    {
        lock (_sync)
        {
            var resolved = ResolveUnlocked(hostId, hostName);
            if (resolved is not null)
                return resolved;

            var name = string.IsNullOrWhiteSpace(hostName) ? UnknownHostName : hostName.Trim();
            var canonical = new CanonicalHostIdentity(hostId, name);
            Register(canonical, [hostId], [name]);
            Save();
            return canonical;
        }
    }

    public IReadOnlyCollection<Guid> GetAliasIds(Guid hostId)
    {
        lock (_sync)
        {
            if (hostId == Guid.Empty)
                return [];

            var canonical = ResolveUnlocked(hostId, null);
            if (canonical is null)
                return [hostId];

            return _byId
                .Where(pair => pair.Value == canonical)
                .Select(pair => pair.Key)
                .Append(canonical.HostId)
                .Distinct()
                .ToList();
        }
    }

    public IReadOnlyCollection<string> GetAliasNames(Guid hostId, string? hostName = null)
    {
        lock (_sync)
        {
            var canonical = ResolveUnlocked(hostId, hostName);
            if (canonical is null)
                return string.IsNullOrWhiteSpace(hostName) ? [] : [hostName.Trim()];

            var names = _namesByCanonical.TryGetValue(canonical, out var known)
                ? known.ToList()
                : [];
            names.Add(canonical.HostName);
            return names
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private CanonicalHostIdentity? ResolveUnlocked(Guid hostId, string? hostName)
    {
        if (hostId != Guid.Empty && _byId.TryGetValue(hostId, out var byId))
            return byId;

        var name = NormalizeName(hostName);
        if (name is not null && _byName.TryGetValue(name, out var byName))
            return byName;

        return null;
    }

    private void RegisterGroup(CanonicalHostIdentity canonical, IEnumerable<DeviceDto> devices)
    {
        var list = devices.ToList();
        Register(
            canonical,
            list.Select(device => device.Id),
            list.Select(device => device.DisplayName));
    }

    private void Register(
        CanonicalHostIdentity canonical,
        IEnumerable<Guid> aliasIds,
        IEnumerable<string> aliasNames)
    {
        if (canonical.HostId == Guid.Empty && string.IsNullOrWhiteSpace(canonical.HostName))
            return;

        foreach (var id in aliasIds.Where(id => id != Guid.Empty))
            _byId[id] = canonical;

        if (canonical.HostId != Guid.Empty)
            _byId[canonical.HostId] = canonical;

        if (!_namesByCanonical.TryGetValue(canonical, out var names))
        {
            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _namesByCanonical[canonical] = names;
        }

        var name = NormalizeName(canonical.HostName);
        if (name is not null)
        {
            _byName[name] = canonical;
            names.Add(name);
        }

        foreach (var aliasName in aliasNames.Select(NormalizeName).OfType<string>())
        {
            // A device name may be shared by two different PCs. Keep the first (server-ranked)
            // mapping for name-only lookups, but still record the alias for the picker.
            if (!_byName.ContainsKey(aliasName))
                _byName[aliasName] = canonical;
            names.Add(aliasName);
        }
    }

    private static DeviceDto? PickCanonicalDevice(IEnumerable<DeviceDto> devices) =>
        devices
            .OrderByDescending(device => (!device.IsRevoked && device.IsApproved ? 4 : 0)
                + (!device.IsRevoked ? 2 : 0)
                + (device.IsCurrentlyOnline ? 1 : 0))
            .ThenByDescending(device => device.LastSeenAt ?? device.LastOnlineAt ?? device.RegisteredAt)
            .ThenByDescending(device => device.RegisteredAt)
            .FirstOrDefault();

    private static string DeviceIdentityKey(DeviceDto device) =>
        string.IsNullOrWhiteSpace(device.MachineHardwareId)
            ? "id:" + device.Id.ToString("N")
            : "hw:" + device.MachineHardwareId.Trim().ToUpperInvariant();

    private static string LocalIdentityKey(HostStorageIdentity record) =>
        record.HostId == Guid.Empty
            ? "name:" + NormalizeName(record.HostName)
            : "id:" + record.HostId.ToString("N");

    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            || string.Equals(trimmed, UnknownHostName, StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
            return;

        try
        {
            var entries = JsonSerializer.Deserialize<List<PersistedAlias>>(File.ReadAllText(_path));
            if (entries is null)
                return;

            foreach (var entry in entries)
            {
                if (entry.CanonicalHostId == Guid.Empty && string.IsNullOrWhiteSpace(entry.CanonicalHostName))
                    continue;

                var canonical = new CanonicalHostIdentity(entry.CanonicalHostId, entry.CanonicalHostName);
                Register(canonical, [entry.HostId], [entry.HostName]);
            }
        }
        catch
        {
            // A corrupt alias file must never stop the Controller; it is rebuilt on refresh.
        }
    }

    private void Save()
    {
        if (_path is null)
            return;

        try
        {
            var entries = (
                from pair in _byId
                let canonical = pair.Value
                select new PersistedAlias
                {
                    HostId = pair.Key,
                    HostName = _namesByCanonical.TryGetValue(canonical, out var names)
                        ? names.FirstOrDefault() ?? canonical.HostName
                        : canonical.HostName,
                    CanonicalHostId = canonical.HostId,
                    CanonicalHostName = canonical.HostName
                })
                .OrderBy(entry => entry.CanonicalHostName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.HostName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            // Persistence is best effort; the in-memory map is still correct for this run.
        }
    }

    private static string? ResolvePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            return Path.GetFullPath(path);

        try
        {
            var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
            var root = string.IsNullOrWhiteSpace(customRoot)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LeoAccess")
                : Path.GetFullPath(customRoot.Trim());
            return Path.Combine(root, "HostIdentity", "aliases.json");
        }
        catch
        {
            return null;
        }
    }

    private sealed class PersistedAlias
    {
        public Guid HostId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public Guid CanonicalHostId { get; set; }
        public string CanonicalHostName { get; set; } = string.Empty;
    }
}
