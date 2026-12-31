using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistHeldSongsTests
{
    [Fact]
    public async Task OrderDecisionRemainsVisibleWithoutAnActionablePreviewDuringWriteRecovery()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        fixture.Link.LastSyncStatus = "error";
        fixture.Link.LastSyncIssueCode = PlaylistSyncIssue.WriteUncertain;
        fixture.Link.BaselineJson = new PlaylistSyncBaseline([]) { OrderConflict = true }.Serialize();
        fixture.Link.PendingWriteJson = new PlaylistSyncBaseline([]).Serialize();
        await fixture.Db.SaveChangesAsync();

        var link = await fixture.GetLinkAsync();
        Assert.True(link.OrderDecisionPending);
        Assert.Null(link.OrderComparison);
        Assert.Equal(PlaylistSyncIssue.WriteUncertain, link.IssueCode);

        fixture.Link.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
        await fixture.Db.SaveChangesAsync();
        Assert.False((await fixture.GetLinkAsync()).OrderDecisionPending);
    }
}
