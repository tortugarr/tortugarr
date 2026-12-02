using System.Text.Json.Nodes;
using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;

namespace Tortugarr.Tests;

public class PrivateTrackerMarkTests
{
    private static JsonObject ArrIndexer(int id, string? baseUrl) => new()
    {
        ["id"] = id,
        ["name"] = $"Indexer {id} (Prowlarr)",
        ["fields"] = baseUrl is null
            ? new JsonArray(new JsonObject { ["name"] = "apiPath", ["value"] = "/api" })
            : new JsonArray(
                new JsonObject { ["name"] = "baseUrl", ["value"] = baseUrl },
                new JsonObject { ["name"] = "apiPath", ["value"] = "/api" }),
    };

    private static JsonObject ProwlarrIndexer(int id, string privacy) => new() { ["id"] = id, ["privacy"] = privacy };

    private static readonly JsonArray Prowlarr = new(
        ProwlarrIndexer(3, "public"),
        ProwlarrIndexer(11, "private"),
        ProwlarrIndexer(12, "semiPrivate"));

    [Fact]
    public void The_arr_indexer_of_a_private_prowlarr_indexer_is_marked_by_the_id_in_its_url()
    {
        // The arr's own id differs from Prowlarr's: only the URL ties them together.
        var arr = new JsonArray(ArrIndexer(9, "http://prowlarr:9696/3/"), ArrIndexer(10, "http://prowlarr:9696/11/"));
        Assert.Equal(new HashSet<int> { 10 }, TortugarrService.PrivateArrIndexerIds(arr, Prowlarr));
    }

    [Fact]
    public void A_url_without_the_trailing_slash_still_counts()
    {
        var arr = new JsonArray(ArrIndexer(5, "http://prowlarr:9696/11"));
        Assert.Equal(new HashSet<int> { 5 }, TortugarrService.PrivateArrIndexerIds(arr, Prowlarr));
    }

    [Fact]
    public void Public_and_semi_private_indexers_are_not_marked()
    {
        var arr = new JsonArray(ArrIndexer(1, "http://prowlarr:9696/3/"), ArrIndexer(2, "http://prowlarr:9696/12/"));
        Assert.Empty(TortugarrService.PrivateArrIndexerIds(arr, Prowlarr));
    }

    [Fact]
    public void An_indexer_not_from_prowlarr_or_without_a_url_is_not_marked()
    {
        var arr = new JsonArray(ArrIndexer(1, "https://tracker.example/api"), ArrIndexer(2, null), null);
        Assert.Empty(TortugarrService.PrivateArrIndexerIds(arr, Prowlarr));
    }
}
