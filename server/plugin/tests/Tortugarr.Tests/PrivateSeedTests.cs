using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;
using Root = Jellyfin.Plugin.Tortugarr.Services.PrivateSeedPlan.Root;
using Import = Jellyfin.Plugin.Tortugarr.Services.PrivateSeedPlan.Import;

namespace Tortugarr.Tests;

public class PrivateSeedTests
{
    // The owner's IncomingRoots shape: kind|Windows path of the library's .incoming|its path in the containers.
    private const string Roots =
        "movies|I:\\-=MOVIES=-\\.incoming|/data/library/14/.incoming\n"
        + "tv|I:\\-=Serier=-\\.incoming|/data/library/13/.incoming\n"
        + "movies|H:\\-=MOVIES=-\\.incoming|/data/library/7/.incoming\n"
        + "broken line\n";

    [Fact]
    public void Library_roots_are_the_folders_that_hold_incoming_on_both_sides()
    {
        var roots = PrivateSeedPlan.LibraryRoots(Roots);
        Assert.Contains(new Root("/data/library/14", "I:\\-=MOVIES=-"), roots);
        Assert.Contains(new Root("/data/library/13", "I:\\-=Serier=-"), roots);
        Assert.Equal(3, roots.Count);
    }

    [Fact]
    public void A_movie_folder_torrent_is_renamed_to_the_imported_file_and_extras_are_skipped()
    {
        var files = new[]
        {
            "Dune.2021.2160p.NORDiC-GRP/Dune.2021.2160p.NORDiC-GRP.mkv",
            "Dune.2021.2160p.NORDiC-GRP/Sample/sample.mkv",
            "Dune.2021.2160p.NORDiC-GRP/Dune.nfo",
        };
        var imports = new[]
        {
            new Import("/data/library/14/.incoming/radarr/Dune.2021.2160p.NORDiC-GRP/Dune.2021.2160p.NORDiC-GRP.mkv",
                       "/data/library/14/Dune (2021) [tmdbid-438631]/Dune (2021) Bluray-2160p.mkv"),
        };
        var plan = PrivateSeedPlan.Make(files, imports, PrivateSeedPlan.LibraryRoots(Roots));
        Assert.NotNull(plan);
        Assert.Equal("I:\\-=MOVIES=-", plan!.SavePath);
        Assert.Equal((0, files[0], "Dune (2021) [tmdbid-438631]/Dune (2021) Bluray-2160p.mkv"), Assert.Single(plan.Renames));
        Assert.Equal(new[] { 1, 2 }, plan.Skip);
    }

    [Fact]
    public void A_single_file_torrent_matches_too()
    {
        var plan = PrivateSeedPlan.Make(
            new[] { "Wisting.S05E01.NORWEGiAN.1080p.WEB.mkv" },
            new[] { new Import("/data/library/13/.incoming/sonarr/Wisting.S05E01.NORWEGiAN.1080p.WEB.mkv", "/data/library/13/Wisting (2019) [tvdbid-372938]/Season 5/Wisting - S05E01 - Episode WEBDL-1080p.mkv") },
            PrivateSeedPlan.LibraryRoots(Roots));
        Assert.Equal("I:\\-=Serier=-", plan!.SavePath);
        Assert.Equal("Wisting (2019) [tvdbid-372938]/Season 5/Wisting - S05E01 - Episode WEBDL-1080p.mkv", Assert.Single(plan.Renames).To);
        Assert.Empty(plan.Skip);
    }

    [Fact]
    public void A_season_pack_maps_every_episode()
    {
        var files = new[] { "Pack/E01.mkv", "Pack/E02.mkv" };
        var imports = new[]
        {
            new Import("/data/library/13/.incoming/sonarr/Pack/E02.mkv", "/data/library/13/Show [tvdbid-1]/Season 1/Show - S01E02.mkv"),
            new Import("/data/library/13/.incoming/sonarr/Pack/E01.mkv", "/data/library/13/Show [tvdbid-1]/Season 1/Show - S01E01.mkv"),
        };
        var plan = PrivateSeedPlan.Make(files, imports, PrivateSeedPlan.LibraryRoots(Roots))!;
        Assert.Equal("Show [tvdbid-1]/Season 1/Show - S01E01.mkv", plan.Renames[0].To);
        Assert.Equal("Show [tvdbid-1]/Season 1/Show - S01E02.mkv", plan.Renames[1].To);
    }

    [Fact]
    public void No_match_or_files_split_over_two_libraries_means_no_plan()
    {
        var roots = PrivateSeedPlan.LibraryRoots(Roots);
        Assert.Null(PrivateSeedPlan.Make(new[] { "a.mkv" }, new[] { new Import("/x/b.mkv", "/data/library/14/B/b.mkv") }, roots));
        Assert.Null(PrivateSeedPlan.Make(
            new[] { "P/a.mkv", "P/b.mkv" },
            new[]
            {
                new Import("/i/P/a.mkv", "/data/library/14/A/a.mkv"),
                new Import("/i/P/b.mkv", "/data/library/7/B/b.mkv"),
            },
            roots));
        Assert.Null(PrivateSeedPlan.Make(new[] { "a.mkv" }, new[] { new Import("/i/a.mkv", "/somewhere/else/a.mkv") }, roots));
    }

    [Theory]
    [InlineData(6.9, 5.0, false)]   // before 7 days: never, whatever the ratio
    [InlineData(7.0, 0.99, false)]  // 7 days but ratio not there yet
    [InlineData(7.0, 1.0, true)]    // 7 days and ratio 1.0
    [InlineData(12.0, 1.3, true)]
    [InlineData(29.9, 0.2, false)]
    [InlineData(30.0, 0.2, true)]   // gives up at 30 days
    public void Stops_after_the_minimum_once_the_ratio_is_reached_or_at_the_maximum(double days, double ratio, bool stop)
    {
        Assert.Equal(stop, PrivateSeedPlan.ShouldStop(TimeSpan.FromDays(days), ratio, 1.0, 7, 30));
    }

    [Fact]
    public void The_ratio_is_uploaded_over_the_size()
    {
        Assert.Equal(0.5, PrivateSeedPlan.Ratio(5, 10));
        Assert.Equal(0, PrivateSeedPlan.Ratio(5, 0));
    }

    [Fact]
    public void The_service_never_deletes_files()
    {
        // Seeding torrents point at the library: removing one with its files would delete the movie.
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "Jellyfin.Plugin.Tortugarr", "Services", "PrivateSeed.cs"));
        Assert.DoesNotContain("deleteFiles: true", source);
        Assert.Matches(@"Delete\([^)]*deleteFiles: false", source);
        Assert.DoesNotMatch(@"\.Delete\([^,]+,\s*true", source);
    }

    [Theory]
    [InlineData("stoppedDL", -2, true)]   // added, limits refused, never started (global limit)
    [InlineData("stoppedUP", -2, true)]
    [InlineData("pausedDL", -2, true)]    // qBittorrent 4.x name
    [InlineData("stalledUP", -1, false)]  // seeding as it should
    [InlineData("checkingDL", -1, false)] // the recheck after a finished attempt
    [InlineData("stoppedUP", -1, false)]  // the user stopped a finished one
    public void HalfAddedOnlyCatchesTorrentsThatWereNeverFinished(string state, double ratioLimit, bool half)
    {
        var t = new System.Text.Json.Nodes.JsonObject { ["state"] = state, ["ratio_limit"] = ratioLimit };
        Assert.Equal(half, PrivateSeedPlan.HalfAdded(t));
    }

    [Fact]
    public void ShareLimitsCarryTheParametersQbittorrent5Requires()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "Jellyfin.Plugin.Tortugarr", "Services", "ServiceClients.cs"));
        Assert.Contains("[\"shareLimitAction\"]", source);
        Assert.Contains("[\"shareLimitsMode\"]", source);
    }
}
