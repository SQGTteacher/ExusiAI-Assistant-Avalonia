using ClassIsland.Views;

namespace ExusiAI.ClassIsland.Tests;

public sealed class SettingsNavigationRevocationTests
{
    [Fact]
    public void ContentEpochChangeDuringAwaitMustNotResumeOldNavigationOrErrorFallback()
    {
        const long capturedEpoch = 41;
        const long afterRevocation = 42;

        Assert.True(SettingsWindowNew.CanResumeAuthorizedNavigation(capturedEpoch, capturedEpoch));
        Assert.False(SettingsWindowNew.CanResumeAuthorizedNavigation(capturedEpoch, afterRevocation));
    }

    [Fact]
    public void RevokedNavigationReleasesBusyOnlyWhileItStillOwnsTheActiveEpoch()
    {
        const long oldEpoch = 41;
        const long newEpoch = 42;

        Assert.True(SettingsWindowNew.ShouldReleaseNavigationBusy(oldEpoch, oldEpoch));
        Assert.False(SettingsWindowNew.ShouldReleaseNavigationBusy(oldEpoch, newEpoch));
        Assert.False(SettingsWindowNew.ShouldReleaseNavigationBusy(oldEpoch, -1));
    }

    [Fact]
    public void NewNavigationCanReclaimBusyLeftByRevokedEpochButNotBusyFromCurrentEpoch()
    {
        const long revokedEpoch = 41;
        const long currentEpoch = 42;

        Assert.True(SettingsWindowNew.CanStartNavigationWhileBusy(currentEpoch, revokedEpoch));
        Assert.False(SettingsWindowNew.CanStartNavigationWhileBusy(currentEpoch, currentEpoch));
        Assert.False(SettingsWindowNew.CanStartNavigationWhileBusy(revokedEpoch, revokedEpoch));
    }
    [Fact]
    public void FailureFromRevokedNavigationMustNotClearBusyTakenByNewEpoch()
    {
        const long revokedEpoch = 41;
        const long newEpoch = 42;

        Assert.True(SettingsWindowNew.ShouldClearNavigationBusyAfterFailure(revokedEpoch, revokedEpoch));
        Assert.False(SettingsWindowNew.ShouldClearNavigationBusyAfterFailure(revokedEpoch, newEpoch));
    }
}
