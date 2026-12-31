using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistHeldSongsTests
{
    [Theory]
    [InlineData("active")]
    [InlineData("missing")]
    public async Task OrderDecisionRemainsVisibleWithoutAnActionablePreviewDuringRecovery(string state)
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        fixture.Link.State = state;
        fixture.Link.LastSyncStatus = "error";
        fixture.Link.BaselineJson = new PlaylistSyncBaseline([]) { OrderConflict = true }.Serialize();
        if (state == "active")
        {
            fixture.Link.LastSyncIssueCode = PlaylistSyncIssue.WriteUncertain;
            fixture.Link.PendingWriteJson = new PlaylistSyncBaseline([]).Serialize();
        }
        await fixture.Db.SaveChangesAsync();

        var link = await fixture.GetLinkAsync();
        Assert.True(link.OrderDecisionPending);
        Assert.Null(link.OrderComparison);
        if (state == "missing") Assert.Equal(PlaylistSyncIssue.MissingPlaylistMessage, link.LastError);
        else Assert.Equal(PlaylistSyncIssue.WriteUncertain, link.IssueCode);

        fixture.Link.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
        await fixture.Db.SaveChangesAsync();
        Assert.False((await fixture.GetLinkAsync()).OrderDecisionPending);
    }
}
