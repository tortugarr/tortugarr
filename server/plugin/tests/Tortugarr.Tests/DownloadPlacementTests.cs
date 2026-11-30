using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;
using T = Jellyfin.Plugin.Tortugarr.Services.DownloadPlacement.Torrent;

namespace Tortugarr.Tests;

public class DownloadPlacementTests
{
    private const long GB = 1L << 30;
    private const string H = @"H:\-=Serier=-\.incoming\sonarr";
    private const string I = @"I:\-=Serier=-\.incoming\sonarr";

    [Fact]
    public void ABurstOfGrabsIsSpreadOverBothDrives()
    {
        // 2026-11-30: three Banshee seasons (109 GB) were all sent to H:.
        var roots = new List<(string, long)> { (H, 110 * GB), (I, 620 * GB) };
        var torrents = new[]
        {
            new T("a", "Banshee S02", H, 38 * GB, 0, 1),
            new T("b", "Banshee S03", H, 39 * GB, 0, 2),
            new T("c", "Banshee S04", H, 32 * GB, 0, 3),
        };
        var moves = DownloadPlacement.Plan(torrents, roots, 25 * GB);
        // S02 and S03 leave 33 GB on H: (over the 25 GB floor); S04 would leave 1 GB: moved.
        var m = Assert.Single(moves);
        Assert.Equal("c", m.Hash);
        Assert.Equal(I, m.To);
    }

    [Fact]
    public void PendingOnDriveCountsEveryUnfinishedTorrentOnThatDrive()
    {
        var list = System.Text.Json.Nodes.JsonNode.Parse("""
            [{"hash":"a","progress":0.1,"amount_left":38,"completed":2,"save_path":"H:\\-=Serier=-\\.incoming\\sonarr"},
             {"hash":"b","progress":0,"amount_left":10,"completed":0,"save_path":"h:/Downloads/prowlarr"},
             {"hash":"c","progress":1,"amount_left":0,"completed":5,"save_path":"H:\\-=MOVIES=-"},
             {"hash":"d","progress":0,"amount_left":7,"completed":0,"save_path":"I:\\-=Serier=-\\.incoming\\sonarr"}]
            """)!.AsArray();
        Assert.Equal(48, TortugarrService.PendingOnDrive(list, @"H:\-=Serier=-\.incoming"));
        Assert.Equal(7, TortugarrService.PendingOnDrive(list, @"I:\-=Serier=-\.incoming"));
    }

    [Fact]
    public void DownloadsThatFitStayWhereTheyAre()
    {
        var roots = new List<(string, long)> { (H, 500 * GB), (I, 620 * GB) };
        var torrents = new[] { new T("a", "x", H, 40 * GB, 0, 1), new T("b", "y", H, 40 * GB, 0, 2) };
        Assert.Empty(DownloadPlacement.Plan(torrents, roots, 25 * GB));
    }

    [Fact]
    public void ADownloadWellUnderWayIsNeverMovedButCountsAgainstItsDrive()
    {
        var roots = new List<(string, long)> { (H, 60 * GB), (I, 620 * GB) };
        var torrents = new[]
        {
            new T("old", "far along", H, 30 * GB, 10 * GB, 1),
            new T("new", "just added", H, 10 * GB, 0, 2),
        };
        var moves = DownloadPlacement.Plan(torrents, roots, 25 * GB);
        Assert.Equal("new", Assert.Single(moves).Hash);
    }

    [Fact]
    public void AMagnetWithoutItsSizeYetIsLeftForTheNextPass()
    {
        var roots = new List<(string, long)> { (H, 1 * GB), (I, 620 * GB) };
        Assert.Empty(DownloadPlacement.Plan(new[] { new T("m", "magnet", H, 0, 0, 1) }, roots, 25 * GB));
    }

    [Fact]
    public void PendingCountsWhatIsStillToComePerDrive()
    {
        var p = DownloadPlacement.Pending(
            new[] { new T("a", "x", H + @"\sub", 5 * GB, 0, 1), new T("b", "y", "h:/-=serier=-/.incoming/sonarr", 3 * GB, 0, 2), new T("c", "z", @"E:\other", 9 * GB, 0, 3) },
            new[] { H, I });
        Assert.Equal(8 * GB, p[H]);
        Assert.Equal(0, p[I]);
    }

    [Fact]
    public void FinishedTorrentsAreNotCounted()
    {
        var done = System.Text.Json.Nodes.JsonNode.Parse("{\"hash\":\"x\",\"progress\":1,\"amount_left\":0}");
        Assert.Null(DownloadPlacement.From(done));
    }

    [Fact]
    public void ATorrentBeingMovedIsNotPlannedAgain()
    {
        var moving = System.Text.Json.Nodes.JsonNode.Parse("{\"hash\":\"x\",\"progress\":0.1,\"state\":\"moving\",\"amount_left\":5}");
        Assert.Null(DownloadPlacement.From(moving));
    }
}
