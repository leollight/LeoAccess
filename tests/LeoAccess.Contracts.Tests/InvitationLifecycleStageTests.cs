using System.Text.Json;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using Xunit;

namespace LeoAccess.Contracts.Tests;

public sealed class InvitationLifecycleStageTests
{
    [Theory]
    [InlineData(InvitationLifecycleState.DownloadStarted, "Download started")]
    [InlineData(InvitationLifecycleState.DownloadPaused, "Download paused")]
    [InlineData(InvitationLifecycleState.DownloadCompleted, "Download completed")]
    [InlineData(InvitationLifecycleState.DownloadFailed, "Download failed")]
    [InlineData(InvitationLifecycleState.DownloadingHostAgent, "Downloading Host Agent")]
    [InlineData(InvitationLifecycleState.InstallationPaused, "Installation paused")]
    [InlineData(InvitationLifecycleState.InstallationCompleted, "Installation completed")]
    [InlineData(InvitationLifecycleState.InstallationFailed, "Installation failed")]
    [InlineData(InvitationLifecycleState.Available, "Available")]
    public void GranularStates_HaveExactFriendlyLabels(InvitationLifecycleState state, string expected)
    {
        Assert.Equal(expected, InvitationLifecycleTransitions.FormatFriendlyState(state));
    }

    [Fact]
    public void GranularStates_AreReachableWithoutChangingLegacyValues()
    {
        Assert.Equal(0, (int)InvitationLifecycleState.Created);
        Assert.Equal(12, (int)InvitationLifecycleState.Failed);
        Assert.True(InvitationLifecycleTransitions.CanTransition(
            InvitationLifecycleState.Created, InvitationLifecycleState.DownloadStarted));
        Assert.True(InvitationLifecycleTransitions.CanTransition(
            InvitationLifecycleState.DownloadStarted, InvitationLifecycleState.DownloadCompleted));
        Assert.True(InvitationLifecycleTransitions.CanTransition(
            InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.InstallationPaused));
        Assert.True(InvitationLifecycleTransitions.CanTransition(
            InvitationLifecycleState.InstallationCompleted, InvitationLifecycleState.Available));
        Assert.False(InvitationLifecycleTransitions.CanTransition(
            InvitationLifecycleState.Revoked, InvitationLifecycleState.DownloadStarted));
    }

    [Fact]
    public void SummaryLifecycleStage_IsAdditiveAndDoesNotChangeLegacyLifecycleState()
    {
        var summary = new InvitationSummaryDto(
            Guid.NewGuid(), "INV_preview", "owner@example.test", null, null,
            "https://connect.example.test", "HOST-01", null,
            DevicePermissionBundles.FullStealth, true, true,
            InvitationLifecycleState.InstallationStarted,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1),
            null, null, null, 1, null, DateTimeOffset.UnixEpoch, null, null,
            null, null, null, 1, 0, "Owner", InvitationLimitMode.TotalConnections,
            false, 0, null, InvitationDocumentFormat.None, null, 0, null,
            InvitationLinkKind.Zoom, "Zoom Meeting", DateTimeOffset.UnixEpoch,
            null, null, InvitationLifecycleState.DownloadingHostAgent);

        var json = JsonSerializer.Serialize(summary);
        Assert.Contains("\"LifecycleState\":\"InstallationStarted\"", json, StringComparison.Ordinal);
        Assert.Contains("\"LifecycleStage\":\"DownloadingHostAgent\"", json, StringComparison.Ordinal);
    }
}
