using System.Text.Json.Nodes;
using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;

namespace Tortugarr.Tests;

/// <summary>2026-12-03: Sonarr's "release was matched to series by ID. Automatic import is not possible."</summary>
public class IdMatchImportTests
{
    private static JsonObject Record(string id, string state, params string[] messages) => new()
    {
        ["downloadId"] = id,
        ["trackedDownloadState"] = state,
        ["statusMessages"] = new JsonArray(new JsonObject
        {
            ["title"] = "Show.S01",
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)m).ToArray()),
        }),
    };

    private const string SeriesById = "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible. See the FAQ for details.";

    [Fact]
    public void Only_downloads_blocked_for_an_id_match_are_picked_once_each()
    {
        var queue = new JsonObject
        {
            ["records"] = new JsonArray(
                Record("A", "importBlocked", SeriesById),
                Record("A", "importBlocked", SeriesById),     // one row per episode, same download
                Record("B", "importBlocked", "Found matching movie via grab history, but release was matched to movie by ID. Manual Import required."),
                Record("C", "importBlocked", "Not an upgrade for existing episode file(s)"),
                Record("D", "downloading", SeriesById)),
        };
        Assert.Equal(new[] { "A", "B" }, IdMatchImportPlan.Blocked(queue));
    }

    private static JsonObject File(string path, int? seriesId, int[] episodeIds, params string[] rejections) => new()
    {
        ["path"] = path,
        ["folderName"] = "Show.S01",
        ["series"] = seriesId is int s ? new JsonObject { ["id"] = s } : null,
        ["episodes"] = new JsonArray(episodeIds.Select(e => (JsonNode)new JsonObject { ["id"] = e }).ToArray()),
        ["quality"] = new JsonObject { ["quality"] = new JsonObject { ["name"] = "WEBDL-1080p" } },
        ["languages"] = new JsonArray(new JsonObject { ["name"] = "Norwegian" }),
        ["releaseGroup"] = "GRP",
        ["releaseType"] = "seasonPack",
        ["rejections"] = new JsonArray(rejections.Select(r => (JsonNode)new JsonObject { ["reason"] = r }).ToArray()),
    };

    [Fact]
    public void The_import_takes_the_matched_files_without_rejections()
    {
        var items = new JsonArray(
            File("/dl/Show.S01E01.mkv", 84, new[] { 101 }),
            File("/dl/Show.S01E02.mkv", 84, new[] { 102 }),
            File("/dl/Show.S01E03.mkv", 84, new[] { 103 }, "Not an upgrade"),
            File("/dl/sample.mkv", null, Array.Empty<int>()));
        var cmd = IdMatchImportPlan.Command(items, isMovie: false, "HASH")!;
        Assert.Equal("ManualImport", (string?)cmd["name"]);
        Assert.Equal("auto", (string?)cmd["importMode"]);
        var files = (JsonArray)cmd["files"]!;
        Assert.Equal(2, files.Count);
        Assert.Equal(84, (int?)files[0]!["seriesId"]);
        Assert.Equal(101, (int?)files[0]!["episodeIds"]![0]);
        Assert.Equal("HASH", (string?)files[1]!["downloadId"]);
        Assert.Equal("WEBDL-1080p", (string?)files[0]!["quality"]!["quality"]!["name"]);
    }

    [Fact]
    public void A_movie_file_needs_its_movie()
    {
        var items = new JsonArray(
            new JsonObject { ["path"] = "/dl/Film.mkv", ["movie"] = new JsonObject { ["id"] = 32 } },
            new JsonObject { ["path"] = "/dl/Other.mkv" });
        var files = (JsonArray)IdMatchImportPlan.Command(items, isMovie: true, "H")!["files"]!;
        Assert.Single(files);
        Assert.Equal(32, (int?)files[0]!["movieId"]);
    }

    [Fact]
    public void Nothing_to_import_gives_no_command()
    {
        Assert.Null(IdMatchImportPlan.Command(new JsonArray(File("/dl/x.mkv", 84, new[] { 1 }, "Sample")), false, "H"));
        Assert.Null(IdMatchImportPlan.Command(null, false, "H"));
    }
}
