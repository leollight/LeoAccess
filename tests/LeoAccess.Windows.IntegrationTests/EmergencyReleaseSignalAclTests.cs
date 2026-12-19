using System.Security.AccessControl;
using System.Security.Principal;
using LeoAccess.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class EmergencyReleaseSignalAclTests
{
    [Fact]
    public void EventAcl_GrantsAuthenticatedUsersModifyAndSynchronize_AndTriggerStillWorks()
    {
        var name = $@"Local\LeoAccess.EmergencyAclTest.{Guid.NewGuid():N}";
        using var fired = new ManualResetEventSlim();
        using var listener = EmergencyReleaseSignal.StartListener(() => fired.Set(), name);
        using var handle = EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.ReadPermissions);

        var security = handle.GetAccessControl();
        var authenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        Assert.Contains(
            rules.Cast<EventWaitHandleAccessRule>(),
            rule => rule.AccessControlType == AccessControlType.Allow
                && rule.IdentityReference == authenticatedUsers
                && (rule.EventWaitHandleRights & EventWaitHandleRights.Modify) != 0
                && (rule.EventWaitHandleRights & EventWaitHandleRights.Synchronize) != 0);

        Assert.True(EmergencyReleaseSignal.Trigger(name));
        Assert.True(fired.Wait(TimeSpan.FromSeconds(2)), "The emergency-release event must reach its listener.");
    }
}
