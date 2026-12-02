using Prose.Core.Services;

namespace Prose.UnitTests;

[TestFixture]
public class HomeStatsRefreshServiceTests
{
    [Test]
    public void HomeStats_RefreshesWhileAClientIsActive_AndStandsDownWhenIdle()
    {
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        Assert.Multiple(() =>
        {
            Assert.That(HomeStatsRefreshService.ShouldRefresh(5, 15, now.AddMinutes(-1), now), Is.True);
            Assert.That(HomeStatsRefreshService.ShouldRefresh(5, 15, now.AddMinutes(-15), now), Is.False);
            Assert.That(HomeStatsRefreshService.ShouldRefresh(5, 0, now.AddDays(-1), now), Is.True, "0 = never stand down");
            Assert.That(HomeStatsRefreshService.ShouldRefresh(0, 15, now, now), Is.False, "0 = off");
        });
    }
}
