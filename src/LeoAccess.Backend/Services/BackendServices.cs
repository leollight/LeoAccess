using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Hubs;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Epoch for the short-lived JWT revocation negative cache. Any revocation increments
/// the epoch so an already-cached "not revoked" answer cannot outlive the logout that
/// made it wrong.
/// </summary>
public static class JwtRevocationCache
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RecentlyRevoked = new(StringComparer.Ordinal);
    private static long _version;

    public static long Version => Volatile.Read(ref _version);

    public static bool IsRevoked(string jti) =>
        !string.IsNullOrWhiteSpace(jti) && RecentlyRevoked.ContainsKey(jti);

    public static void Revoke(string jti)
    {
        if (string.IsNullOrWhiteSpace(jti))
            return;

        RecentlyRevoked[jti] = DateTimeOffset.UtcNow;
        if (RecentlyRevoked.Count > 4096)
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
            foreach (var pair in RecentlyRevoked)
            {
                if (pair.Value < cutoff)
                    RecentlyRevoked.TryRemove(pair.Key, out _);
            }
        }

        Invalidate();
    }

    public static void Invalidate() => Interlocked.Increment(ref _version);
}

/// <summary>
/// Short-lived epoch for the user-auth validation snapshot. Role, disable, delete,
/// email and security-stamp changes must increment it so an already-cached token
/// validation cannot survive the mutation.
/// </summary>
public static class UserAuthCache
{
    private static long _version;

    public static long Version => Volatile.Read(ref _version);

    public static void Invalidate() => Interlocked.Increment(ref _version);
}

public sealed record UserAuthSnapshot(
    bool IsDisabled,
    bool IsDeleted,
    bool EmailVerified,
    DateTimeOffset? ActivatedAt,
    string SecurityStamp,
    string Role);

public sealed record SessionParticipantVerification(
    bool IsAuthorised,
    string ParticipantRole,
    string ActorIdentity,
    string FailureReason,
    bool RelayOnlyEnforced = true,
    DevicePermission EffectivePermissions = DevicePermission.None,
    Guid TargetDeviceId = default,
    Guid? ActorUserId = null);

public interface ISessionParticipantAuthorizer
{
    Task<SessionParticipantVerification> VerifyParticipantAsync(
        ClaimsPrincipal? principal,
        Guid sessionId,
        CancellationToken cancellationToken);

    Task<(bool IsValid, string FailureReason)> VerifyActiveDeviceCredentialAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken);
}

public sealed class SessionParticipantAuthorizer : ISessionParticipantAuthorizer
{
    private readonly ApplicationDbContext _db;
    private readonly ISessionAuthorisationService _sessionAuth;
    private readonly SecurityOptions _securityOptions;
    private readonly IHostEnvironment _env;

    public SessionParticipantAuthorizer(
        ApplicationDbContext db,
        ISessionAuthorisationService sessionAuth,
        SecurityOptions securityOptions,
        IHostEnvironment env)
    {
        _db = db;
        _sessionAuth = sessionAuth;
        _securityOptions = securityOptions;
        _env = env;
    }

    public async Task<(bool IsValid, string FailureReason)> VerifyActiveDeviceCredentialAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return (false, "Caller is not authenticated.");

        var participantType = principal.FindFirst("participant_type")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
            return (true, string.Empty);

        var jti = principal.FindFirst("jti")?.Value;
        if (!string.IsNullOrWhiteSpace(jti))
        {
            var isRevokedToken = await _db.RevokedCredentials
                .AnyAsync(r => r.CredentialJti == jti, cancellationToken);
            if (isRevokedToken)
                return (false, "Device credential has been revoked.");
        }

        var deviceClaim = principal.FindFirst("device_id")?.Value;
        if (!Guid.TryParse(deviceClaim, out var deviceId) || deviceId == Guid.Empty)
            return (false, "Device identity claim is missing or invalid.");

        var device = await _db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
        if (device is null || device.IsRevoked || !device.IsApproved)
            return (false, "Device is missing, revoked, or no longer approved.");

        var fpClaim = principal.FindFirst("device_fingerprint")?.Value;
        if (string.IsNullOrWhiteSpace(fpClaim))
            return (false, "Device cryptographic key fingerprint claim is missing.");

        var keyStillActive = await _db.DeviceKeys.AsNoTracking()
            .AnyAsync(k => k.DeviceId == deviceId && k.Fingerprint == fpClaim && k.RevokedAt == null, cancellationToken);
        if (!keyStillActive)
            return (false, "Device key bound to this credential has been revoked or superseded by re-enrolment.");

        return (true, string.Empty);
    }

    public async Task<SessionParticipantVerification> VerifyParticipantAsync(
        ClaimsPrincipal? principal,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return new(false, string.Empty, string.Empty, "Caller is not authenticated.");

        var session = await _db.Sessions
            .AsNoTracking()
            .Include(s => s.HostDevice)
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);

        if (session is null)
            return new(false, string.Empty, string.Empty, "Session does not exist.");

        if (SessionStateTransitions.IsTerminal(session.State) || session.State == SessionState.Created)
            return new(false, string.Empty, string.Empty, $"Session state '{session.State}' is not active for signalling.");

        if (session.HostDevice.IsRevoked || !session.HostDevice.IsApproved)
            return new(false, string.Empty, string.Empty, "Target host device is revoked or not approved.");

        var jti = principal.FindFirst("jti")?.Value;
        if (!string.IsNullOrWhiteSpace(jti))
        {
            var isRevokedToken = await _db.RevokedCredentials
                .AnyAsync(r => r.CredentialJti == jti, cancellationToken);
            if (isRevokedToken)
                return new(false, string.Empty, string.Empty, "Caller credential has been revoked.");
        }

        var controllerUser = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, cancellationToken);
        if (controllerUser is null || controllerUser.IsDisabled)
            return new(false, string.Empty, string.Empty, "User account is missing or disabled.");

        var enforceEmailVerification = !_env.IsDevelopment() || _securityOptions.RequireEmailVerification;
        if (enforceEmailVerification && !controllerUser.EmailVerified)
            return new(false, string.Empty, string.Empty, "User email address has not been verified.");

        var grant = await _db.DevicePermissions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == controllerUser.Id && p.DeviceId == session.HostDeviceId, cancellationToken);
        var isOwner = session.HostDevice.OwnerUserId == controllerUser.Id;
        var effectivePermissions = PermissionResolution.Resolve(
            _sessionAuth,
            controllerUser.Role,
            grant?.Permissions ?? DevicePermission.None,
            isOwner,
            hasExplicitGrantRecord: grant is not null,
            hostConsentedCeiling: session.HostDevice.ConsentedPermissions,
            controllerUser.PermissionCeiling,
            controllerUser.PermissionSelection);
        var controllerIsAdmin = AppRoles.IsAdministrator(controllerUser.Role);

        if (!_sessionAuth.CanInitiateSession(
            session.HostDevice.IsApproved,
            session.HostDevice.IsRevoked,
            session.RequestUnattended,
            session.HostDevice.UnattendedAccessEnabled,
            (grant?.AllowUnattendedAccess ?? false) || (isOwner && session.HostDevice.UnattendedAccessEnabled),
            effectivePermissions,
            controllerIsAdmin))
        {
            return new(false, string.Empty, string.Empty, "User no longer holds active ViewScreen or unattended permission for this device.");
        }

        var participantType = principal.FindFirst("participant_type")?.Value;
        if (string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
        {
            var deviceClaim = principal.FindFirst("device_id")?.Value;
            if (!Guid.TryParse(deviceClaim, out var deviceId) || deviceId != session.HostDeviceId)
                return new(false, string.Empty, string.Empty, "Authenticated device is not the host of this session.");

            var (deviceCredValid, deviceFailure) = await VerifyActiveDeviceCredentialAsync(principal, cancellationToken);
            if (!deviceCredValid)
                return new(false, string.Empty, string.Empty, deviceFailure);

            return new(true, "HostDevice", session.HostDevice.DisplayName, string.Empty, session.RelayOnlyEnforced, effectivePermissions, session.HostDeviceId, controllerUser.Id);
        }

        var userClaim = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userClaim, out var userId))
            return new(false, string.Empty, string.Empty, "User identity claim is missing.");

        if (session.ControllerUserId != userId)
            return new(false, string.Empty, string.Empty, "User is not a participant in this session.");

        var tokenStamp = principal.FindFirst("sec_stamp")?.Value;
        if (!string.IsNullOrWhiteSpace(controllerUser.SecurityStamp)
            && !string.Equals(tokenStamp, controllerUser.SecurityStamp, StringComparison.Ordinal))
        {
            return new(false, string.Empty, string.Empty, "User session has been invalidated after a password reset or security update.");
        }

        return new(true, "ControllerUser", controllerUser.Email, string.Empty, session.RelayOnlyEnforced, effectivePermissions, session.HostDeviceId, userId);
    }
}

public sealed record TrackedDeviceConnection(
    string ConnectionId,
    Guid DeviceId,
    string Fingerprint,
    string? Jti,
    Action AbortConnection);

public sealed record TrackedDeviceToken(
    string Jti,
    string Fingerprint,
    DateTimeOffset ExpiresAt);

public sealed class SignallingConnectionTracker
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, string>> _memberships = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, TrackedDeviceConnection>> _deviceConnections = new();
    private readonly object _deviceConnectionsGate = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, TrackedDeviceToken>> _issuedDeviceTokens = new();
    private readonly ConcurrentDictionary<string, byte> _invalidatedConnections = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, DateTimeOffset>> _userConnections = new();

    public void RegisterUserConnection(Guid userId, string connectionId, DateTimeOffset nowUtc)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(connectionId))
            return;
        var connections = _userConnections.GetOrAdd(userId, _ => new ConcurrentDictionary<string, DateTimeOffset>());
        connections[connectionId] = nowUtc;
    }

    public void RemoveUserConnection(Guid userId, string connectionId)
    {
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(connectionId))
            return;
        if (_userConnections.TryGetValue(userId, out var connections))
        {
            connections.TryRemove(connectionId, out _);
            if (connections.IsEmpty)
            {
                // Remove the exact dictionary instance. A blind TryRemove(userId) can
                // discard a fresh connection registered by another request between the
                // IsEmpty check and the removal.
                _userConnections.TryRemove(
                    new KeyValuePair<Guid, ConcurrentDictionary<string, DateTimeOffset>>(userId, connections));
            }
        }
    }

    public bool HasActiveUserConnection(Guid userId) =>
        _userConnections.TryGetValue(userId, out var connections) && !connections.IsEmpty;

    public void RegisterMembership(string connectionId, Guid sessionId, string participantRole)
    {
        if (_invalidatedConnections.ContainsKey(connectionId))
            return;

        var sessions = _memberships.GetOrAdd(connectionId, _ => new ConcurrentDictionary<Guid, string>());
        sessions[sessionId] = participantRole;
    }

    public bool IsSessionMember(string connectionId, Guid sessionId) =>
        !_invalidatedConnections.ContainsKey(connectionId)
        && _memberships.TryGetValue(connectionId, out var sessions)
        && sessions.ContainsKey(sessionId);

    public bool IsConnectionInvalidated(string connectionId) =>
        _invalidatedConnections.ContainsKey(connectionId);

    private readonly ConcurrentDictionary<Guid, RemoteInputTrackerState> _remoteInputStates = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _auditThrottle = new();
    private readonly ConcurrentDictionary<Guid, HostPresenceSnapshot> _devicePresence = new();

    public sealed record HostPresenceSnapshot(
        DateTimeOffset LastHeartbeatUtc,
        DeviceStatus ReportedStatus,
        DateTimeOffset? HubDisconnectedAtUtc,
        string? PowerState,
        bool IsSessionLocked,
        string? Detail);

    public void RecordDeviceHeartbeat(
        Guid deviceId,
        DeviceStatus reportedStatus,
        string? powerState,
        bool? isSessionLocked,
        string? detail,
        DateTimeOffset nowUtc)
    {
        if (deviceId == Guid.Empty) return;
        PruneDevicePresence(nowUtc);
        _devicePresence.AddOrUpdate(
            deviceId,
            _ => new HostPresenceSnapshot(
                nowUtc,
                reportedStatus,
                reportedStatus is DeviceStatus.Online or DeviceStatus.InSession ? null : nowUtc,
                powerState,
                isSessionLocked ?? false,
                detail),
            (_, existing) => existing with
            {
                LastHeartbeatUtc = nowUtc,
                ReportedStatus = reportedStatus,
                HubDisconnectedAtUtc = reportedStatus is DeviceStatus.Online or DeviceStatus.InSession ? null : existing.HubDisconnectedAtUtc,
                PowerState = powerState ?? existing.PowerState,
                IsSessionLocked = isSessionLocked ?? existing.IsSessionLocked,
                Detail = detail ?? existing.Detail
            });
    }

    public void RecordDeviceHubConnected(Guid deviceId, DateTimeOffset nowUtc)
    {
        if (deviceId == Guid.Empty) return;
        PruneDevicePresence(nowUtc);
        _devicePresence.AddOrUpdate(
            deviceId,
            _ => new HostPresenceSnapshot(nowUtc, DeviceStatus.Online, null, "Awake", false, "Host connected via signalling."),
            (_, existing) => existing with
            {
                LastHeartbeatUtc = nowUtc,
                HubDisconnectedAtUtc = null,
                PowerState = "Awake",
                Detail = "Host connected via signalling."
            });
    }

    public void RecordDeviceHubDisconnected(Guid deviceId, DateTimeOffset nowUtc)
    {
        if (deviceId == Guid.Empty) return;
        PruneDevicePresence(nowUtc);
        _devicePresence.AddOrUpdate(
            deviceId,
            _ => new HostPresenceSnapshot(nowUtc, DeviceStatus.Unreachable, nowUtc, null, false, "Host signalling connection dropped."),
            (_, existing) =>
            {
                // "Suspend" is only trusted when the suspend heartbeat arrived just before the drop
                // (a genuine Windows sleep). A stale Suspend from hours ago must not keep the device
                // marked "asleep" after the Agent restarts (for example during an agent update).
                var suspendIsFresh = string.Equals(existing.PowerState, "Suspend", StringComparison.OrdinalIgnoreCase)
                    && nowUtc - existing.LastHeartbeatUtc <= TimeSpan.FromMinutes(2);
                return existing with
                {
                    HubDisconnectedAtUtc = nowUtc,
                    PowerState = suspendIsFresh ? existing.PowerState : null,
                    Detail = suspendIsFresh
                        ? "Host laptop entered Sleep/Suspend."
                        : "Host signalling connection dropped; waiting for recovery."
                };
            });
    }

    public HostPresenceSnapshot? GetDevicePresence(Guid deviceId) =>
        _devicePresence.TryGetValue(deviceId, out var snap) ? snap : null;

    private void PruneDevicePresence(DateTimeOffset now)
    {
        if (_devicePresence.Count <= 256)
            return;

        foreach (var pair in _devicePresence)
        {
            if (now - pair.Value.LastHeartbeatUtc >= TimeSpan.FromHours(24))
                _devicePresence.TryRemove(pair.Key, out _);
        }
    }

    public bool HasActiveDeviceConnection(Guid deviceId) =>
        _deviceConnections.TryGetValue(deviceId, out var conns) && !conns.IsEmpty;

    /// <summary>
    /// Snapshot of the live signalling connection ids for a device. Used by the control plane to
    /// attach the device connection to a session channel automatically (the per-user Host Agent
    /// does not call JoinSessionChannel itself on every release).
    /// </summary>
    public IReadOnlyList<string> GetDeviceConnectionIds(Guid deviceId) =>
        _deviceConnections.TryGetValue(deviceId, out var conns)
            ? conns.Keys.ToList()
            : Array.Empty<string>();

    private sealed class RemoteInputTrackerState
    {
        public readonly object Sync = new();
        public long LastSequence;
        public readonly Queue<DateTimeOffset> WindowTimestamps = new();
    }

    public bool TryValidateAndRecordRemoteInput(
        Guid sessionId,
        long sequenceNumber,
        int maxEventsPerSecond,
        bool exemptFromRateLimit,
        DateTimeOffset nowUtc,
        out string reason)
    {
        var state = _remoteInputStates.GetOrAdd(sessionId, _ => new RemoteInputTrackerState());
        lock (state.Sync)
        {
            if (sequenceNumber <= state.LastSequence)
            {
                reason = $"Replayed or out-of-order input sequence ({sequenceNumber} <= {state.LastSequence}).";
                return false;
            }

            if (!exemptFromRateLimit)
            {
                var cutoff = nowUtc.AddSeconds(-1);
                while (state.WindowTimestamps.Count > 0 && state.WindowTimestamps.Peek() < cutoff)
                    state.WindowTimestamps.Dequeue();

                if (state.WindowTimestamps.Count >= maxEventsPerSecond)
                {
                    reason = $"Remote input rate limit exceeded ({maxEventsPerSecond}/s).";
                    return false;
                }

                state.WindowTimestamps.Enqueue(nowUtc);
            }

            state.LastSequence = sequenceNumber;
            reason = string.Empty;
            return true;
        }
    }

    public void ClearRemoteInputState(Guid sessionId) =>
        _remoteInputStates.TryRemove(sessionId, out _);

    public bool ShouldRecordThrottledAudit(string key, TimeSpan cooldown)
    {
        var now = DateTimeOffset.UtcNow;
        if (_auditThrottle.TryGetValue(key, out var last) && now - last < cooldown)
            return false;

        // The key space is caller-controlled (host, session and audit labels). Prune
        // old throttle windows so long-running processes do not grow without bound.
        if (_auditThrottle.Count > 512)
        {
            foreach (var pair in _auditThrottle)
            {
                if (now - pair.Value >= TimeSpan.FromHours(1))
                    _auditThrottle.TryRemove(pair.Key, out _);
            }
        }

        _auditThrottle[key] = now;
        return true;
    }

    public void RemoveSessionMembership(string connectionId, Guid sessionId)
    {
        if (_memberships.TryGetValue(connectionId, out var sessions))
        {
            sessions.TryRemove(sessionId, out _);
        }
    }

    public void TrackIssuedDeviceToken(Guid deviceId, string jti, string fingerprint, DateTimeOffset expiresAt)
    {
        if (deviceId == Guid.Empty || string.IsNullOrWhiteSpace(jti))
            return;

        var tokens = _issuedDeviceTokens.GetOrAdd(deviceId, _ => new ConcurrentDictionary<string, TrackedDeviceToken>());
        var now = DateTimeOffset.UtcNow;
        foreach (var existing in tokens)
        {
            if (existing.Value.ExpiresAt <= now)
                tokens.TryRemove(existing.Key, out _);
        }
        tokens[jti] = new TrackedDeviceToken(jti, fingerprint, expiresAt);
    }

    public IReadOnlyList<TrackedDeviceToken> ConsumeTrackedDeviceTokens(Guid deviceId, string? activeFingerprintToKeep = null) =>
        ConsumeTrackedDeviceTokens(
            deviceId,
            activeFingerprintToKeep is null ? null : [activeFingerprintToKeep]);

    public IReadOnlyList<TrackedDeviceToken> ConsumeTrackedDeviceTokens(
        Guid deviceId,
        IReadOnlyCollection<string>? activeFingerprintsToKeep)
    {
        if (!_issuedDeviceTokens.TryGetValue(deviceId, out var tokens))
            return Array.Empty<TrackedDeviceToken>();

        var now = DateTimeOffset.UtcNow;
        var consumed = new List<TrackedDeviceToken>();
        foreach (var kvp in tokens)
        {
            if (kvp.Value.ExpiresAt <= now)
            {
                tokens.TryRemove(kvp.Key, out _);
                continue;
            }

            var keep = activeFingerprintsToKeep is { Count: > 0 }
                && activeFingerprintsToKeep.Contains(kvp.Value.Fingerprint, StringComparer.Ordinal);
            if (!keep)
            {
                if (tokens.TryRemove(kvp.Key, out var removed))
                    consumed.Add(removed);
            }
        }

        return consumed;
    }

    public void RegisterDeviceConnection(
        Guid deviceId,
        string connectionId,
        string fingerprint,
        string? jti,
        Action abortConnection)
    {
        lock (_deviceConnectionsGate)
        {
            var connections = _deviceConnections.GetOrAdd(deviceId, _ => new ConcurrentDictionary<string, TrackedDeviceConnection>());
            connections[connectionId] = new TrackedDeviceConnection(connectionId, deviceId, fingerprint, jti, abortConnection);
        }
    }

    public IReadOnlyList<TrackedDeviceConnection> InvalidateObsoleteDeviceConnections(
        Guid deviceId,
        string? validFingerprintToKeep = null) =>
        InvalidateObsoleteDeviceConnections(
            deviceId,
            validFingerprintToKeep is null ? null : [validFingerprintToKeep]);

    public IReadOnlyList<TrackedDeviceConnection> InvalidateObsoleteDeviceConnections(
        Guid deviceId,
        IReadOnlyCollection<string>? validFingerprintsToKeep)
    {
        if (!_deviceConnections.TryGetValue(deviceId, out var connections))
            return Array.Empty<TrackedDeviceConnection>();

        var revoked = new List<TrackedDeviceConnection>();
        foreach (var kvp in connections)
        {
            var entry = kvp.Value;
            var keep = validFingerprintsToKeep is { Count: > 0 }
                && validFingerprintsToKeep.Contains(entry.Fingerprint, StringComparer.Ordinal);
            if (!keep)
            {
                _invalidatedConnections[entry.ConnectionId] = 0;
                _memberships.TryRemove(entry.ConnectionId, out _);
                if (connections.TryRemove(entry.ConnectionId, out var removed))
                    revoked.Add(removed);
            }
        }

        return revoked;
    }

    public bool UnregisterDeviceConnection(Guid deviceId, string connectionId)
    {
        _invalidatedConnections.TryRemove(connectionId, out _);
        lock (_deviceConnectionsGate)
        {
            if (!_deviceConnections.TryGetValue(deviceId, out var connections))
                return false;

            connections.TryRemove(connectionId, out _);
            if (!connections.IsEmpty)
                return false;

            // The gate prevents a concurrent reconnect from adding to this bucket
            // between the IsEmpty check and the removal.
            _deviceConnections.TryRemove(
                new KeyValuePair<Guid, ConcurrentDictionary<string, TrackedDeviceConnection>>(deviceId, connections));
            return true;
        }
    }

    public IReadOnlyList<(Guid SessionId, string ParticipantRole)> RemoveConnectionWithMemberships(string connectionId)
    {
        _invalidatedConnections.TryRemove(connectionId, out _);
        if (_memberships.TryRemove(connectionId, out var sessions) && !sessions.IsEmpty)
            return sessions.Select(kvp => (kvp.Key, kvp.Value)).ToList();
        return Array.Empty<(Guid, string)>();
    }

    public void RemoveConnection(string connectionId)
    {
        _memberships.TryRemove(connectionId, out _);
        _invalidatedConnections.TryRemove(connectionId, out _);
    }
}

public sealed record DeviceChallengeRecord(Guid DeviceId, string NonceBase64, DateTimeOffset ExpiresAt);

public interface IDeviceChallengeStore
{
    Task<DeviceChallengeRecord> IssueChallengeAsync(Guid deviceId, CancellationToken cancellationToken);
    Task<bool> TryConsumeChallengeAsync(Guid deviceId, string nonceBase64, CancellationToken cancellationToken);
}

public sealed class EfDeviceChallengeStore : IDeviceChallengeStore
{
    private static readonly SemaphoreSlim InMemoryLock = new(1, 1);
    private readonly ApplicationDbContext _db;

    public EfDeviceChallengeStore(ApplicationDbContext db) => _db = db;

    public async Task<DeviceChallengeRecord> IssueChallengeAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-5);

        if (_db.Database.IsRelational())
        {
            await _db.DeviceChallenges
                .Where(c => c.DeviceId == deviceId && (c.ExpiresAt <= cutoff || c.ConsumedAt != null))
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            await InMemoryLock.WaitAsync(cancellationToken);
            try
            {
                var stale = await _db.DeviceChallenges
                    .Where(c => c.DeviceId == deviceId && (c.ExpiresAt <= cutoff || c.ConsumedAt != null))
                    .ToListAsync(cancellationToken);
                if (stale.Count > 0)
                {
                    _db.DeviceChallenges.RemoveRange(stale);
                }
            }
            finally
            {
                InMemoryLock.Release();
            }
        }

        var nonceBytes = RandomNumberGenerator.GetBytes(32);
        var nonceBase64 = Convert.ToBase64String(nonceBytes);
        var nonceHash = HashNonceBytes(nonceBytes);
        var expiresAt = now.AddSeconds(60);

        _db.DeviceChallenges.Add(new DeviceChallengeEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = deviceId,
            NonceHash = nonceHash,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            ConsumedAt = null
        });
        await _db.SaveChangesAsync(cancellationToken);

        return new DeviceChallengeRecord(deviceId, nonceBase64, expiresAt);
    }

    public async Task<bool> TryConsumeChallengeAsync(Guid deviceId, string nonceBase64, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(nonceBase64))
            return false;

        byte[] nonceBytes;
        try
        {
            nonceBytes = Convert.FromBase64String(nonceBase64.Trim());
        }
        catch
        {
            return false;
        }

        if (nonceBytes.Length < 16)
            return false;

        var nonceHash = HashNonceBytes(nonceBytes);
        var now = DateTimeOffset.UtcNow;

        if (_db.Database.IsRelational())
        {
            var affected = await _db.DeviceChallenges
                .Where(c => c.DeviceId == deviceId
                    && c.NonceHash == nonceHash
                    && c.ConsumedAt == null
                    && c.ExpiresAt > now)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(c => c.ConsumedAt, now),
                    cancellationToken);

            return affected == 1;
        }

        await InMemoryLock.WaitAsync(cancellationToken);
        try
        {
            var challenge = await _db.DeviceChallenges
                .FirstOrDefaultAsync(c => c.DeviceId == deviceId
                    && c.NonceHash == nonceHash
                    && c.ConsumedAt == null
                    && c.ExpiresAt > now,
                    cancellationToken);

            if (challenge is null)
                return false;

            challenge.ConsumedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            InMemoryLock.Release();
        }
    }

    private static string HashNonceBytes(byte[] nonceBytes)
    {
        var hash = SHA256.HashData(nonceBytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public interface IEffectiveRelayService
{
    Task<RelayOptions> GetEffectiveOptionsAsync(CancellationToken cancellationToken);
    Task<ITurnCredentialProvider> GetTurnCredentialProviderAsync(CancellationToken cancellationToken);
}

public sealed class EffectiveRelayService : IEffectiveRelayService
{
    private readonly ApplicationDbContext _db;
    private readonly RelayOptions _baseOptions;

    public EffectiveRelayService(ApplicationDbContext db, RelayOptions baseOptions)
    {
        _db = db;
        _baseOptions = baseOptions;
    }

    public async Task<RelayOptions> GetEffectiveOptionsAsync(CancellationToken cancellationToken)
    {
        var stored = await _db.DeploymentSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (stored is null)
            return _baseOptions;

        var storedStunUrls = string.IsNullOrWhiteSpace(stored.StunUrls)
            ? _baseOptions.StunUrls
            : stored.StunUrls.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new RelayOptions
        {
            Host = string.IsNullOrWhiteSpace(stored.TurnHost) ? _baseOptions.Host : stored.TurnHost,
            Port = stored.TurnPort is > 0 and < 65536 ? stored.TurnPort : _baseOptions.Port,
            TlsPort = _baseOptions.TlsPort,
            Transport = string.IsNullOrWhiteSpace(stored.TurnTransport) ? _baseOptions.Transport : stored.TurnTransport,
            EnableTcpFallback = _baseOptions.EnableTcpFallback,
            EnableTlsFallback = _baseOptions.EnableTlsFallback,
            Realm = string.IsNullOrWhiteSpace(stored.TurnRealm) ? _baseOptions.Realm : stored.TurnRealm,
            PublicBaseUrl = string.IsNullOrWhiteSpace(stored.BackendBaseUrl) ? _baseOptions.PublicBaseUrl : stored.BackendBaseUrl,
            RelayOnly = stored.RelayOnly,
            SharedSecret = _baseOptions.SharedSecret,
            StunUrls = storedStunUrls
        };
    }

    public async Task<ITurnCredentialProvider> GetTurnCredentialProviderAsync(CancellationToken cancellationToken)
    {
        var effective = await GetEffectiveOptionsAsync(cancellationToken);
        return new TurnCredentialProvider(effective.SharedSecret, effective.BuildTurnUris(), effective.RelayOnly);
    }
}

public sealed class ControlPlaneNotifier
{
    private readonly IHubContext<SignallingHub> _hubContext;
    private readonly SignallingConnectionTracker _tracker;

    public ControlPlaneNotifier(IHubContext<SignallingHub> hubContext, SignallingConnectionTracker tracker)
    {
        _hubContext = hubContext;
        _tracker = tracker;
    }

    public async Task NotifyDeviceUpdatedAsync(DeviceDto device, CancellationToken ct)
    {
        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("DeviceUpdated", device, ct);
        if (device.OwnerUserId is Guid ownerId && ownerId != Guid.Empty)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(ownerId))
                .SendAsync("DeviceUpdated", device, ct);
        }
    }

    public async Task NotifyKeylogUpdatedAsync(Guid deviceId, Guid? ownerUserId, CancellationToken ct)
    {
        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("KeylogUpdated", deviceId, ct);
        if (ownerUserId is Guid ownerId && ownerId != Guid.Empty)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(ownerId))
                .SendAsync("KeylogUpdated", deviceId, ct);
        }
    }

    public async Task NotifySessionUpdatedAsync(SessionDto session, CancellationToken ct)
    {
        if (SessionStateTransitions.IsTerminal(session.State))
            SignallingHub.InvalidateSessionVerifications(sessionId: session.Id);

        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("SessionUpdated", session, ct);
        if (session.ControllerUserId != Guid.Empty)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(session.ControllerUserId))
                .SendAsync("SessionUpdated", session, ct);
        }
    }

    public Task NotifyPermissionUpdatedAsync(PermissionDto permission, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup).SendAsync("PermissionUpdated", permission, ct);

    public Task NotifyAuditCreatedAsync(AuditEventDto audit, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup).SendAsync("AuditCreated", audit, ct);

    public Task NotifyControllerDeviceUpdatedAsync(ControllerDeviceDto device, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup).SendAsync("ControllerDeviceUpdated", device, ct);

    public async Task NotifyInvitationUpdatedAsync(
        InvitationSummaryDto invitation,
        CancellationToken ct,
        Guid? issuedByUserId = null)
    {
        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("InvitationUpdated", invitation, ct);

        if (invitation.OwnerUserId is Guid ownerId && ownerId != Guid.Empty)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(ownerId))
                .SendAsync("InvitationUpdated", invitation, ct);
        }

        if (issuedByUserId is Guid issuerId
            && issuerId != Guid.Empty
            && issuerId != invitation.OwnerUserId)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(issuerId))
                .SendAsync("InvitationUpdated", invitation, ct);
        }
    }

    public Task NotifyRepeatInvitationPendingAsync(DeviceDto pendingItem, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup).SendAsync("RepeatInvitationPending", pendingItem, ct);

    public async Task NotifyRepeatInvitationResolvedAsync(Guid deviceId, RepeatInvitationResolutionDto resolution, CancellationToken ct)
    {
        await _hubContext.Clients.Group(SignallingHub.DeviceGroupName(deviceId))
            .SendAsync("RepeatInvitationResolved", resolution, ct);
        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("RepeatInvitationResolved", resolution, ct);
    }

    public Task NotifyHostUpdateAvailableAsync(HostUpdateNotificationDto notification, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.AllDevicesGroup)
            .SendAsync("HostUpdateAvailable", notification, ct);

    public Task NotifyUserNotificationAsync(Guid userId, UserNotificationDto notification, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.UserGroupName(userId))
            .SendAsync("NotificationCreated", notification, ct);

    public Task NotifyUserPermissionUpdatedAsync(UserDto user, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("UserPermissionUpdated", user, ct);

    public Task NotifyCameraRevokedAsync(Guid sessionId, string reason, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.SessionGroupName(sessionId))
            .SendAsync("CameraRevoked", new SessionTerminationDto(sessionId, reason), ct);

    public Task NotifySessionAuthorisedToDeviceAsync(Guid deviceId, SessionGrantPayload grant, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.DeviceGroupName(deviceId))
            .SendAsync("SessionAuthorised", grant, ct);

    /// <summary>
    /// Adds every live signalling connection of the device to the session channel group and records
    /// the tracker membership. The hub's ForwardOffer/ForwardAnswer/ForwardIceCandidate methods use
    /// the session group and EnsureActiveMembershipAsync requires the tracker membership, so both
    /// steps are required. This is what lets the Host receive the controller's offer even when the
    /// installed agent predates the explicit JoinSessionChannel call.
    /// </summary>
    public async Task AttachDeviceToSessionChannelAsync(Guid deviceId, Guid sessionId, CancellationToken ct)
    {
        if (deviceId == Guid.Empty || sessionId == Guid.Empty)
            return;

        var group = SignallingHub.SessionGroupName(sessionId);
        foreach (var connectionId in _tracker.GetDeviceConnectionIds(deviceId))
        {
            if (_tracker.IsConnectionInvalidated(connectionId))
                continue;

            _tracker.RegisterMembership(connectionId, sessionId, "device");
            await _hubContext.Groups.AddToGroupAsync(connectionId, group, ct);
        }
    }

    /// <summary>Best-effort removal of a device connection from an ended session channel.</summary>
    public async Task DetachDeviceFromSessionChannelAsync(Guid deviceId, Guid sessionId, CancellationToken ct)
    {
        if (deviceId == Guid.Empty || sessionId == Guid.Empty)
            return;

        var group = SignallingHub.SessionGroupName(sessionId);
        foreach (var connectionId in _tracker.GetDeviceConnectionIds(deviceId))
        {
            _tracker.RemoveSessionMembership(connectionId, sessionId);
            await _hubContext.Groups.RemoveFromGroupAsync(connectionId, group, ct);
        }
    }

    public Task NotifyDeviceRevokedAsync(Guid deviceId, string reason, CancellationToken ct) =>
        _hubContext.Clients.Group(SignallingHub.DeviceGroupName(deviceId))
            .SendAsync("DeviceRevoked", new SessionTerminationDto(Guid.Empty, reason), ct);

    public async Task NotifyDeviceDeletedAsync(Guid deviceId, Guid? ownerUserId, CancellationToken ct)
    {
        await _hubContext.Clients.Group(SignallingHub.ControlPlaneGroup)
            .SendAsync("DeviceDeleted", deviceId, ct);
        if (ownerUserId is Guid ownerId && ownerId != Guid.Empty)
        {
            await _hubContext.Clients.Group(SignallingHub.UserGroupName(ownerId))
                .SendAsync("DeviceDeleted", deviceId, ct);
        }
    }

    public Task NotifySessionRevokedAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        SignallingHub.InvalidateSessionVerifications(sessionId: sessionId);
        SignallingHub.ClearSessionAnswerOwner(sessionId);
        _tracker.ClearRemoteInputState(sessionId);
        return _hubContext.Clients.Group(SignallingHub.SessionGroupName(sessionId))
            .SendAsync("SessionRevoked", new SessionTerminationDto(sessionId, reason), ct);
    }

    public Task DisconnectObsoleteDeviceConnectionsAsync(
        Guid deviceId,
        string? validFingerprintToKeep,
        string reason,
        CancellationToken ct) =>
        DisconnectObsoleteDeviceConnectionsAsync(
            deviceId,
            validFingerprintToKeep is null ? null : [validFingerprintToKeep],
            reason,
            ct);

    public async Task DisconnectObsoleteDeviceConnectionsAsync(
        Guid deviceId,
        IReadOnlyCollection<string>? validFingerprintsToKeep,
        string reason,
        CancellationToken ct)
    {
        var obsoleteConnections = _tracker.InvalidateObsoleteDeviceConnections(deviceId, validFingerprintsToKeep);
        if (obsoleteConnections.Count == 0)
            return;

        var connectionIds = obsoleteConnections.Select(c => c.ConnectionId).ToList();
        try
        {
            await _hubContext.Clients.Clients(connectionIds)
                .SendAsync("DeviceRevoked", new SessionTerminationDto(Guid.Empty, reason), ct);
        }
        catch
        {
            // Best-effort revocation notification before forcefully aborting obsolete connections.
        }

        foreach (var entry in obsoleteConnections)
        {
            try
            {
                entry.AbortConnection();
            }
            catch
            {
                // Ignore if already disconnected.
            }
        }
    }
}

public static class EntityMappers
{
    public static string HashToken(string rawToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static readonly TimeSpan DefaultHeartbeatTimeout = TimeSpan.FromSeconds(90);

    public static DeviceStatus ResolveEffectiveDeviceStatus(
        DeviceEntity device,
        SignallingConnectionTracker.HostPresenceSnapshot? presence,
        bool? hasActiveConnection,
        DateTimeOffset? nowUtc = null,
        TimeSpan? heartbeatTimeout = null)
    {
        if (device.IsRevoked)
            return DeviceStatus.Revoked;
        if (!device.IsApproved)
            return DeviceStatus.PendingApproval;

        var status = device.Status;
        if (hasActiveConnection == true)
        {
            // A live SignalR connection is stronger evidence than a stale database status.
            // Before this, an Offline row left behind by a disconnect/server restart stayed
            // Offline even though the Host had reconnected and was heartbeating normally.
            if (status == DeviceStatus.InSession)
                return DeviceStatus.InSession;
            if (status == DeviceStatus.Sleeping
                || string.Equals(presence?.PowerState, "Suspend", StringComparison.OrdinalIgnoreCase))
            {
                return DeviceStatus.Sleeping;
            }

            return DeviceStatus.Online;
        }

        if (hasActiveConnection == false
            && status is DeviceStatus.Online or DeviceStatus.InSession or DeviceStatus.Reconnecting or DeviceStatus.Unreachable)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            var timeout = heartbeatTimeout ?? DefaultHeartbeatTimeout;
            var lastSeen = presence?.LastHeartbeatUtc ?? device.LastSeenAt ?? device.LastOnlineAt;
            if (lastSeen is null || (now - lastSeen.Value) >= timeout)
            {
                // Only a recent Suspend report means the host is really asleep; a stale one (for example
                // left over from before an agent restart/update) must resolve to Offline instead.
                var suspendIsRecent = string.Equals(presence?.PowerState, "Suspend", StringComparison.OrdinalIgnoreCase)
                    && lastSeen is not null
                    && now - lastSeen.Value < TimeSpan.FromMinutes(10);
                return suspendIsRecent
                    ? DeviceStatus.Sleeping
                    : DeviceStatus.Offline;
            }
        }

        return status;
    }

    public static DeviceDto ToDto(
        DeviceEntity device,
        string? activeFingerprint = null,
        bool includeNetworkAddresses = false,
        SignallingConnectionTracker.HostPresenceSnapshot? presence = null,
        bool includePublicIpOnly = false,
        bool? hasActiveConnection = null,
        TimeSpan? heartbeatTimeout = null,
        DevicePermission effectivePermissions = DevicePermission.None,
        string? enrolmentLinkName = null,
        string? enrolmentTokenPreview = null,
        Guid? pendingInvitationRequestId = null,
        bool isRepeatInvitationApproval = false)
    {
        var fp = activeFingerprint
            ?? device.Keys.OrderByDescending(k => k.CreatedAt).FirstOrDefault(k => k.RevokedAt == null)?.Fingerprint
            ?? device.Keys.OrderByDescending(k => k.CreatedAt).FirstOrDefault()?.Fingerprint
            ?? string.Empty;

        var effectiveStatus = ResolveEffectiveDeviceStatus(device, presence, hasActiveConnection, heartbeatTimeout: heartbeatTimeout);
        var availabilityDetail = effectiveStatus == DeviceStatus.Offline && device.Status != DeviceStatus.Offline
            ? "Host offline (no active connection or recent heartbeat)."
            : presence?.Detail ?? effectiveStatus switch
            {
                DeviceStatus.Sleeping => "Host laptop is asleep (lid closed or Windows Sleep).",
                DeviceStatus.Unreachable => "Host is temporarily unreachable; waiting for network or wake recovery.",
                DeviceStatus.Reconnecting => "Host is reconnecting after wake or network change.",
                DeviceStatus.InSession => presence?.IsSessionLocked == true
                    ? "Active session — Host Windows desktop is locked."
                    : "Active remote support session (Shared Screen).",
                DeviceStatus.Online => presence?.IsSessionLocked == true
                    ? "Host online (Windows lock screen)."
                    : "Host online and ready.",
                DeviceStatus.Offline => "Host offline.",
                DeviceStatus.Revoked => "Device access revoked.",
                _ => "Pending approval."
            };

        var effectiveLastSeen = presence?.LastHeartbeatUtc ?? device.LastSeenAt ?? device.LastOnlineAt;

        return new DeviceDto(
            device.Id,
            device.DisplayName,
            device.OperatingSystem,
            device.AppVersion,
            fp,
            effectiveStatus,
            device.IsApproved,
            device.IsRevoked,
            device.UnattendedAccessEnabled,
            device.RegisteredAt,
            device.LastOnlineAt,
            new DeviceCapabilitiesDto(
                device.MonitorCount,
                device.SupportsWindowsGraphicsCapture,
                device.SupportsDxgiDuplication,
                device.PreferredEncoder,
                device.SupportsHardwareEncoding,
                device.SupportsAudioCapture),
            device.OwnerUserId,
            device.OwnerEmail,
            device.MachineHardwareId,
            device.EnrolmentMode,
            (includeNetworkAddresses || includePublicIpOnly) ? device.LastObservedPublicIp : null,
            includeNetworkAddresses ? device.LastReportedPrivateIp : null,
            device.ConsentedPermissions,
            device.ConsentedUnattendedAccess,
            LastHeartbeatAt: effectiveLastSeen,
            AvailabilityDetail: availabilityDetail,
            IsInteractiveSessionLocked: presence?.IsSessionLocked ?? false,
            LastConnectedAt: device.LastConnectedAt,
            LastDisconnectedAt: device.LastDisconnectedAt,
            LastSeenAt: effectiveLastSeen,
            ReconnectedAt: device.ReconnectedAt,
            ActivityState: device.ActivityState,
            ActivityUpdatedAt: device.ActivityUpdatedAt,
            LastCameraSnapshotAt: device.LastCameraSnapshotAt,
            LastCameraVideoAt: device.LastCameraVideoAt,
            HostState: ResolveHostState(device, presence, hasActiveConnection),
            EffectivePermissions: effectivePermissions,
            EnrolmentLinkName: enrolmentLinkName,
            EnrolmentTokenPreview: enrolmentTokenPreview,
            PendingInvitationRequestId: pendingInvitationRequestId,
            IsRepeatInvitationApproval: isRepeatInvitationApproval,
            InstalledPackageSha256: device.InstalledPackageSha256);
    }

    public static DeviceDto ToPendingQueueDto(
        HostInvitationRequestEntity req,
        DeviceEntity device,
        EnrolmentTokenEntity? token,
        bool includeNetworkAddresses = false,
        bool includePublicIpOnly = false)
    {
        var linkName = token?.LinkName
            ?? (token?.DocumentFileName is { Length: > 0 } documentName
                ? System.IO.Path.GetFileNameWithoutExtension(documentName)
                : null);

        return new DeviceDto(
            device.Id,
            string.IsNullOrWhiteSpace(req.RequestedDisplayName) ? device.DisplayName : req.RequestedDisplayName!,
            string.IsNullOrWhiteSpace(req.RequestedOperatingSystem) ? device.OperatingSystem : req.RequestedOperatingSystem!,
            string.IsNullOrWhiteSpace(req.RequestedAppVersion) ? device.AppVersion : req.RequestedAppVersion!,
            req.ProposedKeyFingerprint ?? string.Empty,
            DeviceStatus.PendingApproval,
            IsApproved: false,
            IsRevoked: false,
            UnattendedAccessEnabled: req.ProposedUnattendedAccess,
            RegisteredAt: req.CreatedAt,
            LastOnlineAt: device.LastOnlineAt,
            Capabilities: new DeviceCapabilitiesDto(
                device.MonitorCount,
                device.SupportsWindowsGraphicsCapture,
                device.SupportsDxgiDuplication,
                device.PreferredEncoder,
                device.SupportsHardwareEncoding,
                device.SupportsAudioCapture),
            OwnerUserId: req.ProposedOwnerUserId ?? device.OwnerUserId,
            OwnerEmail: req.ProposedOwnerEmail ?? device.OwnerEmail,
            MachineHardwareId: device.MachineHardwareId,
            EnrolmentMode: req.ProposedEnrolmentMode,
            ObservedPublicIp: (includeNetworkAddresses || includePublicIpOnly) ? req.ObservedPublicIp : null,
            ReportedPrivateIp: includeNetworkAddresses ? req.ReportedPrivateIp : null,
            ConsentedPermissions: req.ProposedPermissions,
            ConsentedUnattendedAccess: req.ProposedUnattendedAccess,
            LastHeartbeatAt: device.LastSeenAt ?? device.LastOnlineAt,
            AvailabilityDetail: "Repeat invitation awaiting approval (existing Host stays active).",
            HostState: HostState.PendingApproval,
            EffectivePermissions: req.ProposedPermissions,
            EnrolmentLinkName: linkName,
            EnrolmentTokenPreview: token?.TokenPreview,
            PendingInvitationRequestId: req.Id,
            IsRepeatInvitationApproval: req.IsRepeatInvitation);
    }

    public static HostInvitationRequestDto ToDto(
        HostInvitationRequestEntity req,
        DeviceEntity? device,
        EnrolmentTokenEntity? token) =>
        new(
            req.Id,
            req.DeviceId,
            req.EnrolmentTokenId,
            req.Status,
            req.IsRepeatInvitation,
            string.IsNullOrWhiteSpace(req.RequestedDisplayName)
                ? (device?.DisplayName ?? "Unknown Host")
                : req.RequestedDisplayName!,
            token?.LinkName
                ?? (token?.DocumentFileName is { Length: > 0 } documentName
                    ? System.IO.Path.GetFileNameWithoutExtension(documentName)
                    : null),
            token?.TokenPreview,
            req.ProposedOwnerUserId,
            req.ProposedOwnerEmail,
            req.ProposedPermissions,
            req.ProposedUnattendedAccess,
            req.ProposedEnrolmentMode,
            req.ObservedPublicIp,
            req.ReportedPrivateIp,
            ToLegacyLifecycleState(req.LifecycleState),
            req.CreatedAt,
            req.OpenedAt,
            req.InstallationStartedAt,
            req.CancelledAt,
            req.CompletedAt,
            req.ReviewedAt,
            req.ReviewedByEmail,
            req.Notes);

    public static HostState ResolveHostState(
        DeviceEntity device,
        SignallingConnectionTracker.HostPresenceSnapshot? presence = null,
        bool? hasActiveConnection = null,
        TimeSpan? heartbeatTimeout = null)
    {
        var effectiveStatus = ResolveEffectiveDeviceStatus(device, presence, hasActiveConnection, heartbeatTimeout: heartbeatTimeout);
        if (effectiveStatus == DeviceStatus.InSession)
            return HostState.InUse;

        var powerState = presence?.PowerState?.Trim();
        if (effectiveStatus == DeviceStatus.Sleeping
            || string.Equals(powerState, "Suspend", StringComparison.OrdinalIgnoreCase)
            || string.Equals(powerState, "Hibernate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(powerState, "Hibernating", StringComparison.OrdinalIgnoreCase))
        {
            return HostState.Hibernating;
        }

        if (string.Equals(device.ActivityState?.Trim(), "Active", StringComparison.OrdinalIgnoreCase))
            return HostState.InUse;

        if (presence?.IsSessionLocked == true
            || string.Equals(device.ActivityState?.Trim(), "Locked", StringComparison.OrdinalIgnoreCase))
        {
            return HostState.ScreenLocked;
        }

        if (string.Equals(device.ActivityState?.Trim(), "Idle", StringComparison.OrdinalIgnoreCase))
            return HostState.Idle;

        if (effectiveStatus == DeviceStatus.Revoked)
            return HostState.Revoked;

        if (effectiveStatus == DeviceStatus.PendingApproval)
            return HostState.PendingApproval;

        if (effectiveStatus == DeviceStatus.Offline)
        {
            return string.Equals(powerState, "Shutdown", StringComparison.OrdinalIgnoreCase)
                || string.Equals(powerState, "PoweredOff", StringComparison.OrdinalIgnoreCase)
                || string.Equals(powerState, "Off", StringComparison.OrdinalIgnoreCase)
                ? HostState.SwitchedOff
                : HostState.Offline;
        }

        if (effectiveStatus == DeviceStatus.Online)
            return HostState.Available;

        return HostState.Unknown;
    }

    public static SessionDto ToDto(SessionEntity session) =>
        ToDto(session, DevicePermission.None);

    public static SessionDto ToDto(
        SessionEntity session,
        DevicePermission grantedPermissions,
        DeviceEntity? host = null,
        SignallingConnectionTracker.HostPresenceSnapshot? presence = null) =>
        new(
            session.Id,
            session.HostDeviceId,
            session.ControllerUserId,
            session.ControllerDeviceId,
            session.ControllerDeviceName,
            session.State,
            session.RelayOnlyEnforced,
            session.SelectedCandidateType,
            session.RequestUnattended,
            session.CreatedAt,
            session.ConnectedAt,
            session.EndedAt,
            session.EndReason,
            DevicePermissionGroups.Normalize(
                grantedPermissions
                & ConnectionAccessPolicy.PermissionsForLevel(grantedPermissions, session.AccessLevel)),
            HostPublicIp: host?.LastObservedPublicIp,
            HostPrivateIp: host?.LastReportedPrivateIp,
            HostState: host is null ? HostState.Unknown : ResolveHostState(host, presence),
            AccessLevel: session.AccessLevel,
            LeonCharged: session.LeonCharged,
            LeonReference: session.LeonReference,
            IsLocalTest: session.IsLocalTest);

    public static AuditEventDto ToDto(AuditEventEntity evt) =>
        new(
            evt.Id,
            evt.EventType,
            evt.ActorEmail,
            evt.TargetDeviceId,
            evt.SessionId,
            AuditSecretRedactor.Sanitize(evt.Summary),
            evt.OccurredAt);

    public static ControllerDeviceDto ToDto(ControllerDeviceEntity entity) =>
        new(
            entity.Id,
            entity.UserId,
            entity.UserEmail,
            entity.DeviceName,
            entity.OperatingSystem,
            entity.AppVersion,
            entity.PublicKeyFingerprint,
            entity.TrustStatus,
            entity.RegisteredAt,
            entity.LastSeenAt,
            entity.ApprovedAt,
            entity.ApprovedByEmail,
            entity.RevokedAt,
            entity.RevokedByEmail,
            entity.RevocationReason);

    public static InvitationSummaryDto ToInvitationSummaryDto(
        EnrolmentTokenEntity entity,
        DeviceEntity? enrolledDevice,
        DateTimeOffset now,
        string? fallbackDisplayName = null,
        int activeSimultaneousSessions = 0,
        IReadOnlyList<InvitationHostCycleDto>? hostCycles = null,
        int? documentSizeBytes = null)
    {
        var effectiveState = entity.LifecycleState;
        if (entity.RevokedAt is not null)
        {
            effectiveState = InvitationLifecycleState.Revoked;
        }
        else if (entity.ExpiresAt <= now
                 && entity.UsedByDeviceId is null
                 && InvitationLifecycleTransitions.IsPreEnrolmentState(effectiveState))
        {
            effectiveState = InvitationLifecycleState.Expired;
        }
        else if (enrolledDevice is not null)
        {
            if (enrolledDevice.IsRevoked)
                effectiveState = InvitationLifecycleState.Failed;
            else if (effectiveState is InvitationLifecycleState.Failed
                or InvitationLifecycleState.EnrolmentPending
                or InvitationLifecycleState.AwaitingHostConsent)
            {
                // Preserve pending repeat approvals and rejected invitations accurately rather than
                // letting the already-connected Host device mask them as Active.
            }
            else if (effectiveState == InvitationLifecycleState.InstallationStarted)
            {
                // Only reconcile InstallationStarted when this exact invitation actually enrolled and
                // approved the device (avoid masking a brand-new repeat invitation before approval).
                if (enrolledDevice.IsApproved && enrolledDevice.EnrolledViaTokenId == entity.Id)
                {
                    effectiveState = enrolledDevice.Status is DeviceStatus.Online or DeviceStatus.InSession
                        ? InvitationLifecycleState.Active
                        : InvitationLifecycleState.Approved;
                }
            }
            else if (enrolledDevice.Status is DeviceStatus.Online or DeviceStatus.InSession
                     && (!enrolledDevice.EnrolledViaTokenId.HasValue || enrolledDevice.EnrolledViaTokenId.Value == entity.Id))
                effectiveState = InvitationLifecycleState.Active;
            else if (enrolledDevice.IsApproved && effectiveState == InvitationLifecycleState.Consumed)
                effectiveState = InvitationLifecycleState.Approved;
        }

        var inviterName = !string.IsNullOrWhiteSpace(entity.IssuedByDisplayName) && !entity.IssuedByDisplayName.Contains('@')
            ? entity.IssuedByDisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(fallbackDisplayName) && !fallbackDisplayName.Contains('@')
                ? fallbackDisplayName.Trim()
                : "Leo Access Support");

        // Keep the wire LifecycleState on the legacy enum surface so Controllers installed
        // before the granular stages existed deserialize the payload. New Clients read the
        // additive LifecycleStage field for the exact stage and colour category.
        var legacyState = ToLegacyLifecycleState(effectiveState);

        return new InvitationSummaryDto(
            entity.Id,
            entity.TokenPreview,
            entity.IssuedByEmail,
            entity.ControllerDeviceName,
            entity.OrganisationName,
            entity.ConfiguredBackendUrl ?? string.Empty,
            entity.TargetDeviceName,
            entity.OwnerUserId,
            entity.GrantedPermissions,
            entity.AutoApproveOnEnrol,
            entity.EnableUnattendedOnEnrol,
            legacyState,
            entity.CreatedAt,
            entity.ExpiresAt,
            entity.DeliveredAt,
            entity.OpenedAt,
            entity.DownloadedAt,
            entity.DownloadCount,
            entity.ConsentPromptedAt,
            entity.InstallationStartedAt,
            entity.UsedAt,
            entity.RevokedAt,
            entity.UsedByDeviceId,
            enrolledDevice?.Status,
            entity.LastLifecycleError,
            entity.MaxUses <= 0 ? 1 : entity.MaxUses,
            entity.UsedCount,
            inviterName,
            entity.LimitMode,
            entity.IsReusable,
            activeSimultaneousSessions,
            entity.Notes,
            entity.DocumentFormat,
            entity.DocumentFileName,
            documentSizeBytes ?? entity.Document?.DocumentBytes?.Length ?? 0,
            enrolledDevice?.DisplayName,
            entity.LinkKind,
            entity.LinkName,
            entity.LifecycleUpdatedAt,
            hostCycles,
            enrolledDevice?.LastConnectedAt,
            LifecycleStage: effectiveState == legacyState ? null : effectiveState);
    }

    private static InvitationLifecycleState ToLegacyLifecycleState(InvitationLifecycleState state) => state switch
    {
        InvitationLifecycleState.DownloadStarted => InvitationLifecycleState.InstallationStarted,
        InvitationLifecycleState.DownloadPaused => InvitationLifecycleState.InstallationStarted,
        InvitationLifecycleState.DownloadCompleted => InvitationLifecycleState.Downloaded,
        InvitationLifecycleState.DownloadFailed => InvitationLifecycleState.Failed,
        InvitationLifecycleState.DownloadingHostAgent => InvitationLifecycleState.InstallationStarted,
        InvitationLifecycleState.InstallationPaused => InvitationLifecycleState.InstallationStarted,
        InvitationLifecycleState.InstallationCompleted => InvitationLifecycleState.Consumed,
        InvitationLifecycleState.InstallationFailed => InvitationLifecycleState.Failed,
        InvitationLifecycleState.Available => InvitationLifecycleState.Active,
        _ => state
    };

    /// <summary>
    /// Builds one Host's lifecycle cycle. Reusable invitations serve many Hosts from the
    /// same token, so the token's latest timestamps are only used when they precede this
    /// Host's enrolment; the Host's own registration anchors the rest of its cycle.
    /// </summary>
    public static InvitationHostCycleDto ToHostCycle(
        EnrolmentTokenEntity entity,
        DeviceEntity device,
        DateTimeOffset now)
    {
        var enrolledAt = device.RegisteredAt == default ? (DateTimeOffset?)null : device.RegisteredAt;
        var anchor = enrolledAt ?? now;
        var installationStartedAt = entity.InstallationStartedAt is DateTimeOffset started && started <= anchor
            ? started
            : anchor;
        var downloadedAt = entity.DownloadedAt is DateTimeOffset downloaded && downloaded <= anchor
            ? downloaded
            : (DateTimeOffset?)null;
        var consentAt = entity.ConsentPromptedAt is DateTimeOffset consent && consent <= anchor
            ? consent
            : (DateTimeOffset?)null;

        InvitationLifecycleState state;
        string status;
        if (device.IsRevoked)
        {
            state = InvitationLifecycleState.Failed;
            status = "Revoked / removed";
        }
        else if (!device.IsApproved)
        {
            state = InvitationLifecycleState.EnrolmentPending;
            status = "Enrolled - awaiting approval";
        }
        else if (device.LastConnectedAt is not null || device.Status is DeviceStatus.Online or DeviceStatus.InSession)
        {
            state = InvitationLifecycleState.Active;
            status = "Connected";
        }
        else
        {
            state = InvitationLifecycleState.Approved;
            status = "Installation Completed";
        }

        return new InvitationHostCycleDto(
            device.Id,
            string.IsNullOrWhiteSpace(device.DisplayName) ? "Unknown computer" : device.DisplayName,
            installationStartedAt,
            state,
            status,
            downloadedAt,
            consentAt,
            enrolledAt,
            device.IsApproved ? enrolledAt : null,
            device.LastConnectedAt ?? device.LastOnlineAt ?? device.LastSeenAt);
    }
}

public sealed class HostUpdateMonitorService : BackgroundService
{
    private readonly HostUpdatePackageService _packages;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HostUpdateMonitorService> _log;
    private string? _lastBroadcastKey;

    public HostUpdateMonitorService(
        HostUpdatePackageService packages,
        IServiceScopeFactory scopeFactory,
        ILogger<HostUpdateMonitorService> log)
    {
        _packages = packages;
        _scopeFactory = scopeFactory;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initial = await _packages.TryGetCurrentPackageAsync(stoppingToken);
        if (initial is not null)
            _lastBroadcastKey = $"{initial.Notification.Version}:{initial.Notification.Sha256}";

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var current = await _packages.TryGetCurrentPackageAsync(stoppingToken);
                if (current is null)
                    continue;

                var key = $"{current.Notification.Version}:{current.Notification.Sha256}";
                if (string.Equals(key, _lastBroadcastKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                _lastBroadcastKey = key;
                using var scope = _scopeFactory.CreateScope();
                var notifier = scope.ServiceProvider.GetRequiredService<ControlPlaneNotifier>();
                await notifier.NotifyHostUpdateAvailableAsync(
                    current.Notification with
                    {
                        ForceRepair = true,
                        Reason = "Verified Host package changed; refresh the installed package."
                    },
                    stoppingToken);
                _log.LogInformation(
                    "Broadcast HostUpdateAvailable v{Version} ({Sha}) to connected hosts.",
                    current.Notification.Version,
                    current.Notification.Sha256[..12]);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "HostUpdateMonitorService tick error.");
            }
        }
    }
}
