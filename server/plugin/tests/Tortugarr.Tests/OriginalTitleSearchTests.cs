using System.Text.Json.Nodes;
using Jellyfin.Plugin.Tortugarr.Configuration;
using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;

namespace Tortugarr.Tests;

/// <summary>2026-12-03: "Vikings vs Nazis" found nothing; the tracker had "Vikinger.Vs.Nazister.S01".</summary>
public class OriginalTitleSearchTests
{
    private const string Original = "Vikinger vs. nazister";

    [Fact]
    public void The_query_is_the_original_title_with_the_season_or_episode()
    {
        Assert.Equal("Vikinger vs. nazister S01", OriginalTitleSearch.QueryFor(Original, "Vikings vs Nazis", "season", 1, null));
        Assert.Equal("Vikinger vs. nazister S01E03", OriginalTitleSearch.QueryFor(Original, "Vikings vs Nazis", "episode", 1, 3));
        Assert.Equal("Nordsjøen", OriginalTitleSearch.QueryFor("Nordsjøen", "The Burning Sea", "movie", null, null));
    }

    [Fact]
    public void An_episode_is_also_searched_as_its_season_because_the_tracker_may_have_only_the_pack()
    {
        Assert.Equal(new[] { "Vikingane S01E01", "Vikingane S01" }, OriginalTitleSearch.QueriesFor("Vikingane", "Norsemen", "episode", 1, 1));
        Assert.Equal(new[] { "Vikingane S01" }, OriginalTitleSearch.QueriesFor("Vikingane", "Norsemen", "season", 1, null));
        Assert.Equal(new[] { "Nordsjøen" }, OriginalTitleSearch.QueriesFor("Nordsjøen", "The Burning Sea", "movie", null, null));
        Assert.Empty(OriginalTitleSearch.QueriesFor("Kon-Tiki", "Kon-Tiki", "episode", 1, 1));
    }

    [Theory]
    [InlineData("Vikingane.S01.NORWEGiAN.1080p.NRK.WEB-DL.H.264-GRP", 1)]
    [InlineData("Vikingane S02 720p HDTV DD5.1 x264-GRP", 2)]
    [InlineData("Vikingane.S01E03.NORWEGiAN.1080p.WEB-DL.H.264-GRP", null)]
    [InlineData("Nordsjoen.2021.NORWEGiAN.1080p.BluRay.x264-GRP", null)]
    public void A_pack_names_its_season(string release, int? season) =>
        Assert.Equal(season, OriginalTitleSearch.PackSeason(release));

    [Theory]
    [InlineData("Kon-Tiki", "Kon-Tiki")]
    [InlineData("Kon-Tiki", "Kon Tiki")]
    [InlineData("", "Anything")]
    [InlineData(null, "Anything")]
    public void No_second_search_when_the_original_title_adds_nothing(string? original, string title) =>
        Assert.Null(OriginalTitleSearch.QueryFor(original, title, "movie", null, null));

    [Theory]
    [InlineData("Vikinger.Vs.Nazister.S01.NORWEGiAN.1080p.NRK.WEB-DL.H.264-GRP", "season", 1, null, true)]
    [InlineData("Vikinger.Vs.Nazister.S02.NORWEGiAN.1080p.WEB-DL.H.264-GRP", "season", 1, null, false)]
    [InlineData("Vikinger.Vs.Nazister.S01E03.NORWEGiAN.1080p.WEB-DL.H.264-GRP", "season", 1, null, false)]
    [InlineData("Vikinger.Vs.Nazister.S01E03.NORWEGiAN.1080p.WEB-DL.H.264-GRP", "episode", 1, 3, true)]
    [InlineData("Vikinger.Vs.Nazister.S01E04.NORWEGiAN.1080p.WEB-DL.H.264-GRP", "episode", 1, 3, false)]
    [InlineData("Vikinger.Vs.Nazister.S01.NORWEGiAN.1080p.NRK.WEB-DL.H.264-GRP", "episode", 1, 3, true)]
    [InlineData("Vikinger.Vs.Nazister.S02.NORWEGiAN.1080p.NRK.WEB-DL.H.264-GRP", "episode", 1, 3, false)]
    [InlineData("Vikingane.S02.NORWEGIAN.720p.WEB.x264-GRP", "season", 2, null, false)]
    [InlineData("The.Last.Battle.of.the.Vikings.2012.1080p.WEB", "season", 1, null, false)]
    public void Only_the_asked_season_or_episode_of_this_title_is_kept(string release, string kind, int season, int? episode, bool kept) =>
        Assert.Equal(kept, OriginalTitleSearch.Matches(release, Original, kind, season, episode, null));

    [Theory]
    [InlineData("Nordsjoen.2021.NORWEGiAN.1080p.BluRay.x264-GRP", true)]
    [InlineData("Nordsjøen.2021.NORWEGiAN.1080p.WEB-DL.H.264-GRP", true)]
    [InlineData("Nordsjoeen.2021.NORWEGiAN.1080p.WEB-DL.H.264-GRP", true)]
    [InlineData("Nordsjo.2021.NORWEGiAN.1080p.WEB-DL.H.264-GRP", false)]
    [InlineData("Nordsjoen.2022.NORWEGiAN.1080p.WEB-DL.H.264-GRP", true)]
    [InlineData("Nordsjoen.2015.NORWEGiAN.1080p.WEB-DL.H.264-GRP", false)]
    [InlineData("Nordsjoen.S01.NORWEGiAN.1080p.WEB-DL.H.264-GRP", false)]
    public void A_movie_needs_its_title_and_about_its_year(string release, bool kept) =>
        Assert.Equal(kept, OriginalTitleSearch.Matches(release, "Nordsjøen", "movie", null, null, 2021));

    [Fact]
    public void Aa_and_oe_spellings_match_the_nordic_letters()
    {
        Assert.True(OriginalTitleSearch.Matches("Paa.Sporet.S01.NORWEGiAN.1080p.WEB-DL-GRP", "På sporet", "season", 1, null, null));
        Assert.True(OriginalTitleSearch.Matches("Pa.Sporet.S01.NORWEGiAN.1080p.WEB-DL-GRP", "På sporet", "season", 1, null, null));
    }

    private static JsonObject ArrIndexer(int id, string name, string baseUrl, bool interactive = true) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["enableInteractiveSearch"] = interactive,
        ["fields"] = new JsonArray(new JsonObject { ["name"] = "baseUrl", ["value"] = baseUrl }),
    };

    private static JsonArray Indexers() => new(
        ArrIndexer(9, "Public (Prowlarr)", "http://prowlarr:9696/3/"),
        ArrIndexer(10, "Private (Prowlarr)", "http://prowlarr:9696/11/"));

    [Fact]
    public void Arr_indexers_are_found_by_their_prowlarr_id_and_prowlarr_by_its_address()
    {
        var map = OriginalTitleSearch.ArrIndexersByProwlarrId(Indexers());
        Assert.Equal((10, "Private (Prowlarr)"), map[11]);
        Assert.Equal((9, "Public (Prowlarr)"), map[3]);
        Assert.Equal("http://prowlarr:9696", OriginalTitleSearch.ProwlarrBaseOf(Indexers()));
    }

    private static JsonArray NordicOnlyFor(int indexerId) => new(
        new JsonObject
        {
            ["enabled"] = true,
            ["indexerId"] = indexerId,
            ["required"] = new JsonArray("/\\b(NORDiC|NORWEGiAN)\\b/i"),
            ["ignored"] = new JsonArray(),
        },
        new JsonObject
        {
            ["enabled"] = true,
            ["indexerId"] = 0,
            ["required"] = new JsonArray(),
            ["ignored"] = new JsonArray("/\\b(CAM|TS)\\b/i", "exe"),
        },
        new JsonObject
        {
            ["enabled"] = false,
            ["indexerId"] = 0,
            ["required"] = new JsonArray("NEVER"),
        });

    [Fact]
    public void Release_profiles_apply_as_the_arr_applies_them()
    {
        var profiles = NordicOnlyFor(10);
        Assert.Empty(OriginalTitleSearch.ProfileRejections("Show.S01.NORWEGiAN.1080p.WEB-DL-GRP", 10, profiles));
        Assert.Contains(OriginalTitleSearch.ProfileRejections("Show.S01.1080p.WEB-DL-GRP", 10, profiles), r => r.Contains("required terms"));
        Assert.Empty(OriginalTitleSearch.ProfileRejections("Show.S01.1080p.WEB-DL-GRP", 9, profiles));
        Assert.Contains(OriginalTitleSearch.ProfileRejections("Show.2021.CAM.x264-GRP", 9, profiles), r => r.Contains("terms which are not allowed"));
        Assert.Contains(OriginalTitleSearch.ProfileRejections("Show.2021.1080p.setup.exe", 9, profiles), r => r.Contains("terms which are not allowed"));
    }

    [Fact]
    public void The_hard_rejection_list_drops_a_release_missing_required_terms_once_the_admin_adds_it()
    {
        var cfg = new PluginConfiguration();
        cfg.HardRejectionRegex += "|required terms";
        var r = OriginalTitleSearch.FromProwlarr(Result(11, "Show.S01.1080p.WEB-DL.H.264-GRP"), OriginalTitleSearch.ArrIndexersByProwlarrId(Indexers()), NordicOnlyFor(10))!;
        var (kept, _) = new ReleaseFilter(cfg).Apply(new[] { r }, "season", null);
        Assert.Empty(kept);
    }

    private static JsonObject Result(int prowlarrIndexerId, string title, string downloadUrl = "http://localhost:9696/11/download?link=x") => new()
    {
        ["guid"] = "guid-" + title,
        ["indexerId"] = prowlarrIndexerId,
        ["indexer"] = "ignored",
        ["title"] = title,
        ["size"] = 6_206_227_742L,
        ["seeders"] = 30,
        ["leechers"] = 1,
        ["protocol"] = "torrent",
        ["downloadUrl"] = downloadUrl,
        ["publishDate"] = "2026-11-20T10:00:00Z",
        ["infoHash"] = "abc",
    };

    [Fact]
    public void A_prowlarr_result_becomes_a_release_of_the_arrs_indexer()
    {
        var map = OriginalTitleSearch.ArrIndexersByProwlarrId(Indexers());
        var r = OriginalTitleSearch.FromProwlarr(Result(11, "Vikinger.Vs.Nazister.S01.NORWEGiAN.1080p.NRK.WEB-DL.H.264-GRP"), map, NordicOnlyFor(10),
            link => OriginalTitleSearch.ForArr(link, "http://localhost:9696", "http://prowlarr:9696"));
        Assert.NotNull(r);
        Assert.Equal(10, r!.IndexerId);
        Assert.Equal("Private (Prowlarr)", r.Indexer);
        Assert.Equal("WEBDL-1080p", r.Quality);
        Assert.Equal(1080, r.Resolution);
        Assert.True(r.SeasonPack);
        Assert.True(r.ViaOriginalTitle);
        Assert.Empty(r.Rejections);
        Assert.Equal("http://prowlarr:9696/11/download?link=x", r.DownloadUrl);
    }

    [Fact]
    public void A_result_from_an_indexer_the_arr_does_not_have_is_left_out()
    {
        var map = OriginalTitleSearch.ArrIndexersByProwlarrId(Indexers());
        Assert.Null(OriginalTitleSearch.FromProwlarr(Result(42, "Show.S01.1080p"), map, new JsonArray()));
        Assert.Null(OriginalTitleSearch.FromProwlarr(Result(11, "Show.S01.1080p", downloadUrl: string.Empty), map, new JsonArray()));
    }

    [Theory]
    [InlineData("http://localhost:9696/11/download?a=1", "http://localhost:9696", "http://prowlarr:9696", "http://prowlarr:9696/11/download?a=1")]
    [InlineData("https://tracker.example/dl/1", "http://localhost:9696", "http://prowlarr:9696", "https://tracker.example/dl/1")]
    [InlineData("http://prowlarr:9696/11/download", "http://prowlarr:9696", "http://prowlarr:9696", "http://prowlarr:9696/11/download")]
    [InlineData("http://localhost:9696/11/download", "http://localhost:9696", null, "http://localhost:9696/11/download")]
    public void Links_point_at_prowlarr_as_the_arr_reaches_it(string link, string plugin, string? arr, string expected) =>
        Assert.Equal(expected, OriginalTitleSearch.ForArr(link, plugin, arr));

    [Theory]
    [InlineData("Show.2021.2160p.UHD.BluRay.x265-GRP", "Bluray-2160p", 2160)]
    [InlineData("Show.S01.720p.HDTV.x264-GRP", "HDTV-720p", 720)]
    [InlineData("Show.S01.1080p.WEBRip.x264-GRP", "WEBRip-1080p", 1080)]
    [InlineData("Show.S01.NORWEGiAN", "", 0)]
    public void Quality_is_read_from_the_name(string title, string quality, int resolution) =>
        Assert.Equal((quality, resolution), OriginalTitleSearch.QualityOf(title));

    [Fact]
    public void The_push_names_the_series_or_movie_and_carries_the_link()
    {
        var dto = new ReleaseDto
        {
            Title = "Show.S01.NORWEGiAN.1080p", Size = 5, Indexer = "Private (Prowlarr)", IndexerId = 10,
            DownloadUrl = "http://prowlarr:9696/11/download", PublishDate = DateTimeOffset.Parse("2026-11-20T10:00:00Z"),
        };
        var tv = OriginalTitleSearch.PushBody(dto, isMovie: false, arrId: 84);
        Assert.Equal(84, tv["seriesId"]);
        Assert.False(tv.ContainsKey("movieId"));
        Assert.Equal("http://prowlarr:9696/11/download", tv["downloadUrl"]);
        Assert.Equal(10, tv["indexerId"]);
        Assert.Equal("torrent", tv["protocol"]);

        var magnetOnly = new ReleaseDto { Title = "Film.2021.1080p", MagnetUrl = "magnet:?xt=urn:btih:abc" };
        var movie = OriginalTitleSearch.PushBody(magnetOnly, isMovie: true, arrId: 7);
        Assert.Equal(7, movie["movieId"]);
        Assert.Equal("magnet:?xt=urn:btih:abc", movie["magnetUrl"]);
        Assert.False(movie.ContainsKey("downloadUrl"));
    }
}
