using System.Text.Json;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using Xunit;

namespace LeoAccess.Contracts.Tests;

public sealed class ControlModeContractTests
{
    [Fact]
    public void RemoteControlState_DefaultsToSharedWithoutPrivacy()
    {
        var state = new RemoteControlStateDto(
            Guid.NewGuid(),
            ControlActive: true,
            AudioEnabled: false,
            DevicePermission.ControlMouse,
            DateTimeOffset.UtcNow);

        Assert.Equal(ControlMode.Shared, state.Mode);
        Assert.False(state.PrivacyScreenEnabled);
    }

    [Fact]
    public void RemoteControlState_LegacyJsonWithoutMode_DefaultsToShared()
    {
        var json = """
            {
              "sessionId": "11111111-1111-1111-1111-111111111111",
              "controlActive": true,
              "audioEnabled": false,
              "requestedCapabilities": 2,
              "updatedAtUtc": "2026-12-11T10:00:00Z"
            }
            """;

        var state = JsonSerializer.Deserialize<RemoteControlStateDto>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(state);
        Assert.Equal(ControlMode.Shared, state.Mode);
        Assert.False(state.PrivacyScreenEnabled);
    }

    [Fact]
    public void ControlPolicyState_SerializesModeAndPrivacyAcknowledgement()
    {
        var policy = new ControlPolicyStateDto(
            Guid.NewGuid(),
            ControlMode.Exclusive,
            ControlActive: true,
            ExclusiveEnforced: true,
            PrivacyScreenActive: true,
            Error: null,
            DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(policy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var restored = JsonSerializer.Deserialize<ControlPolicyStateDto>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(restored);
        Assert.Equal(ControlMode.Exclusive, restored.Mode);
        Assert.True(restored.ExclusiveEnforced);
        Assert.True(restored.PrivacyScreenActive);
    }
}
