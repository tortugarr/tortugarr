using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Tortugarr.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tortugarr.Services;

/// <summary>What the app asks to search for (spec 3.2).</summary>
public sealed class SearchRequest
{
    public string Type { get; set; } = string.Empty;   // movie | episode | season

    public int? TmdbId { get; set; }

    public int? TvdbId { get; set; }

    public int? Season { get; set; }

    public int? Episode { get; set; }

    public string Query { get; set; } = string.Empty;   // adult searches

    /// <summary>Spec 3.2: keep releases below the quality minimum (SD), marked sd; every other filter still applies.</summary>
    public bool AllowSd { get; set; }

    public string Key => $"{Type}:{TmdbId}:{TvdbId}:{Season}:{Episode}:{Query}:{AllowSd}";
}

/// <summary>A running or finished search (spec 3.2), kept 30 minutes.</summary>
public sealed class SearchJob
{
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public Guid UserId { get; init; }

    public SearchRequest Request { get; init; } = new();

    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? Finished { get; set; }

    public string Status { get; set; } = "running";

    public object? Result { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>The releases the user was shown, by guid|indexerId - only these can be grabbed.</summary>
    public ConcurrentDictionary<string, ReleaseDto> Shown { get; } = new();

    /// <summary>Adult releases shown (spec 3.9), with their links - never sent to the app.</summary>
    public ConcurrentDictionary<string, ArrRelease> AdultShown { get; } = new();

    public int ArrId { get; set; }

    /// <summary>The Sonarr series of an episode or season search (the release push needs it).</summary>
    public int SeriesId { get; set; }

    public bool IsMovie => Request.Type == "movie";

    /// <summary>The limits of a non-administrator who searched (null for an administrator).</summary>
    public UserLimit? Limit { get; init; }

    /// <summary>Episodes in the searched season, for a limited user's season pack (0 = unknown).</summary>
    public int SeasonEpisodes { get; set; }

    /// <summary>Set when the user cancels; stops the search's calls to Radarr/Sonarr.</summary>
    public CancellationTokenSource Cancel { get; } = new();
}

/// <summary>Everything the routes do, on the server. The app never sees a key.</summary>
public sealed class TortugarrService
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(30);
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<TortugarrService> _log;
    private readonly ConcurrentDictionary<string, SearchJob> _jobs = new();
    private readonly AdultLibraryService _adultLibrary;
    private readonly UserLimitService _limits;
    private readonly SeriesRequestLog _seriesLog;
    private readonly NotifyService _notify;

    public TortugarrService(IHttpClientFactory httpFactory, ILogger<TortugarrService> log, AdultLibraryService adultLibrary, UserLimitService limits, SeriesRequestLog seriesLog, NotifyService notify)
    {
        _notify = notify;
        _seriesLog = seriesLog;
        _httpFactory = httpFactory;
        _log = log;
        _adultLibrary = adultLibrary;
        _limits = limits;
    }

    private static PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    internal HttpClient Http
    {
        get
        {
            var c = _httpFactory.CreateClient("tortugarr");
            c.Timeout = Timeout.InfiniteTimeSpan; // every call has its own deadline
            return c;
        }
    }

    public ArrClient Radarr => new(Http, "Radarr", Cfg.RadarrUrl, Cfg.RadarrApiKey);

    public ArrClient Sonarr => new(Http, "Sonarr", Cfg.SonarrUrl, Cfg.SonarrApiKey);

    public ArrClient Prowlarr => new(Http, "Prowlarr", Cfg.ProwlarrUrl, Cfg.ProwlarrApiKey, "/api/v1");

    /// <summary>Seerr (API v1, X-Api-Key) - only to clear titles after deletes (spec 3.10, 3.11).</summary>
    public ArrClient Seerr => new(Http, "Seerr", Cfg.SeerrUrl, Cfg.SeerrApiKey, "/api/v1");

    /// <summary>The torrent client (qBittorrent, Transmission or Deluge), always in qBittorrent's shape.</summary>
    internal ITorrentClient Qbit => TorrentClient.Create(Http, Cfg.DownloadClientType,
        Cfg.DownloadClientType == "qbittorrent" ? QbitUrl : Cfg.DownloadClientUrl, Cfg.DownloadClientUsername, Cfg.DownloadClientPassword);

    /// <summary>A torrent client is set up (any of the three).</summary>
    internal static bool HasTorrentClient(Configuration.PluginConfiguration c) =>
        TorrentClient.IsTorrent(c.DownloadClientType) && !string.IsNullOrWhiteSpace(c.DownloadClientUrl);

    private static readonly TimeSpan QbitAddressFresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QbitAddressFirstWait = TimeSpan.FromSeconds(3);
    private static (string Url, DateTime At)? _arrQbit;
    private static DateTime _arrQbitTried = DateTime.MinValue;
    private static Task? _arrQbitRefresh;
    private static readonly object ArrQbitLock = new();

    /// <summary>
    /// qBittorrent's address: the one Radarr (else Sonarr) downloads to, so the plugin cannot
    /// drift from the *arrs when the download client is moved there; the configured
    /// DownloadClientUrl when neither answers. Re-read every few minutes in the background.
    /// </summary>
    internal string QbitUrl
    {
        get
        {
            var known = _arrQbit;
            Task? refresh = null;
            lock (ArrQbitLock)
            {
                var stale = DateTime.UtcNow - _arrQbitTried > QbitAddressFresh;
                if (stale && (_arrQbitRefresh is null || _arrQbitRefresh.IsCompleted))
                {
                    _arrQbitTried = DateTime.UtcNow;
                    _arrQbitRefresh = RefreshQbitUrlAsync();
                }

                refresh = _arrQbitRefresh;
            }

            if (known is null && refresh is not null)
            {
                // First use: give the *arr a moment rather than starting on a stale setting.
                refresh.Wait(QbitAddressFirstWait);
                known = _arrQbit;
            }

            return known?.Url ?? Cfg.DownloadClientUrl;
        }
    }

    private async Task RefreshQbitUrlAsync()
    {
        foreach (var (name, arr) in new (string, Func<ArrClient>)[] { ("Radarr", () => Radarr), ("Sonarr", () => Sonarr) })
        {
            try
            {
                var url = ArrQbitAddress.From(
                    await arr().Get("/downloadclient", CancellationToken.None, 10).ConfigureAwait(false));
                if (url is null)
                {
                    continue;
                }

                if (_arrQbit?.Url != url)
                {
                    _log.LogInformation("qBittorrent address from {Arr}: {Url} (plugin setting: {Configured})", name, url, Cfg.DownloadClientUrl);
                }

                _arrQbit = (url, DateTime.UtcNow);
                return;
            }
            catch (Exception e)
            {
                _log.LogDebug(e, "qBittorrent address from {Arr} not available", name);
            }
        }
    }

    /// <summary>The adult library is usable: switched on, Prowlarr set, qBittorrent as the client.</summary>
    public static bool AdultReady(Configuration.PluginConfiguration c) =>
        c.AdultEnabled && HasTorrentClient(c)
        && !string.IsNullOrWhiteSpace(c.ProwlarrUrl) && !string.IsNullOrWhiteSpace(c.ProwlarrApiKey);

    // ------------------------------------------------------------------ capabilities

    public async Task<object> CapabilitiesAsync(bool isAdmin, Guid userId)
    {
        if (AdultReady(Cfg))
        {
            await _adultLibrary.EnsureAsync().ConfigureAwait(false); // creates and hides the library once
        }

        var limit = isAdmin ? null : _limits.For(userId);
        return Capabilities(isAdmin, limit is null ? null : _limits.Describe(limit, userId, DateTimeOffset.UtcNow));
    }

    /// <param name="limits">A limited downloader's limits and use this week; null for everyone else.</param>
    public object Capabilities(bool isAdmin, object? limits = null)
    {
        var c = Cfg;
        var limited = limits is not null;
        bool Has(string url, string key) => !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key);
        var arrs = Has(c.SonarrUrl, c.SonarrApiKey) && Has(c.RadarrUrl, c.RadarrApiKey);
        var qbit = HasTorrentClient(c);
        return new
        {
            apiVersion = 1,
            pluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0",
            isAdmin,
            features = new
            {
                downloadNow = (isAdmin || limited) && arrs,
                downloads = isAdmin && arrs,
                diskSpace = isAdmin && (qbit || arrs),
                videoCheck = isAdmin && arrs && qbit,
                subtitles = isAdmin && arrs && Has(c.BazarrUrl, c.BazarrApiKey),
                deleteTitles = isAdmin && (Has(c.SonarrUrl, c.SonarrApiKey) || Has(c.RadarrUrl, c.RadarrApiKey)),
                missingEpisodes = (isAdmin || limited) && Has(c.SonarrUrl, c.SonarrApiKey),
                freeSpace = isAdmin && qbit && (Has(c.SonarrUrl, c.SonarrApiKey) || Has(c.RadarrUrl, c.RadarrApiKey)),
                adult = isAdmin && AdultReady(c),
                health = isAdmin,
                topLists = !string.IsNullOrWhiteSpace(c.TopLists),
                notifications = _notify.Enabled,
            },
            categories = new { movies = c.MovieCategory, tv = c.TvCategory },
            limits,
        };
    }

    // ------------------------------------------------------------------ search jobs

    public SearchJob StartSearch(Guid userId, SearchRequest req, UserLimit? limit = null)
    {
        Validate(req);
        Cleanup();
        var running = _jobs.Values.FirstOrDefault(j => j.UserId == userId && j.Request.Key == req.Key && j.Status == "running");
        if (running is not null)
        {
            return running; // the same search again: the job that is already running
        }

        var job = new SearchJob { UserId = userId, Request = req, Limit = limit };
        _jobs[job.Id] = job;
        _ = Task.Run(() => RunSearch(job));
        return job;
    }

    public SearchJob? GetJob(Guid userId, string id)
    {
        Cleanup();
        return _jobs.TryGetValue(id, out var j) && j.UserId == userId ? j : null;
    }

    /// <summary>The user cancelled: stop a running search so the same search can start fresh.</summary>
    public bool CancelSearch(Guid userId, string id)
    {
        var job = GetJob(userId, id);
        if (job is null)
        {
            return false;
        }

        if (job.Status == "running")
        {
            job.Cancel.Cancel();
        }

        return true;
    }

    private static void Validate(SearchRequest r)
    {
        var ok = r.Type switch
        {
            "movie" => r.TmdbId > 0,
            "episode" => r.TvdbId > 0 && r.Season >= 0 && r.Episode > 0,
            "season" => r.TvdbId > 0 && r.Season >= 0,
            _ => false,   // adult searches have their own route
        };
        if (!ok)
        {
            throw new ArgumentException("type must be movie (tmdbId), episode (tvdbId, season, episode) or season (tvdbId, season)");
        }
    }

    private void Cleanup()
    {
        foreach (var (id, j) in _jobs)
        {
            if (j.Finished is not null && DateTimeOffset.UtcNow - j.Finished > Keep)
            {
                _jobs.TryRemove(id, out _);
            }
        }
    }

    private async Task RunSearch(SearchJob job)
    {
        var timeout = Math.Max(30, Cfg.SearchTimeoutSeconds);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            job.Result = job.IsMovie ? await SearchMovie(job, timeout, cts.Token).ConfigureAwait(false)
                                     : await SearchTv(job, timeout, cts.Token).ConfigureAwait(false);
            job.Status = "done";
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
        {
            job.Status = "failed";
            job.ErrorCode = "cancelled";
            job.ErrorMessage = "the user cancelled the search";
        }
        catch (OperationCanceledException)
        {
            job.Status = "failed";
            job.ErrorCode = "timeout";
            job.ErrorMessage = $"the search took longer than {timeout} s";
        }
        catch (NotConfiguredException e)
        {
            job.Status = "failed";
            job.ErrorCode = "not_configured";
            job.ErrorMessage = e.Message;
        }
        catch (NoIndexersException e)
        {
            job.Status = "failed";
            job.ErrorCode = "no_indexers";
            job.ErrorMessage = e.Message;
        }
        catch (UpstreamException e)
        {
            job.Status = "failed";
            job.ErrorCode = e.Message.Contains("no answer within", StringComparison.Ordinal) ? "timeout" : "upstream_failed";
            job.ErrorMessage = e.Message;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Tortugarr search failed");
            job.Status = "failed";
            job.ErrorCode = "upstream_failed";
            job.ErrorMessage = e.Message;
        }
        finally
        {
            job.Finished = DateTimeOffset.UtcNow;
            if (job.Status != "done")
            {
                _log.LogInformation("Tortugarr search {Type} ended {Status} ({Code}: {Message}) after {Seconds:0} s",
                    job.Request.Type, job.Status, job.ErrorCode, job.ErrorMessage, (job.Finished.Value - job.Started).TotalSeconds);
            }
        }
    }

    private async Task<object> SearchMovie(SearchJob job, int timeout, CancellationToken ct)
    {
        var radarr = Radarr;
        var movie = await EnsureMovie(radarr, job.Request.TmdbId!.Value, ct).ConfigureAwait(false);
        job.ArrId = (int)movie["id"]!;
        var home = HomeRelease(movie);
        var raw = await radarr.Get($"/release?movieId={job.ArrId}", ct, timeout).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        if (raw.Count == 0)
        {
            await RequireActiveIndexers(radarr, false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(Cfg.ProwlarrUrl) && !string.IsNullOrWhiteSpace(Cfg.ProwlarrApiKey))
            {
                // Its indexers come from Prowlarr, which may have disabled them before the *arr notices.
                await RequireActiveIndexers(Prowlarr, true, ct).ConfigureAwait(false);
            }
        }

        var found = raw.Where(x => x is not null).Select(x => ArrRelease.FromJson(x!)).ToList();
        var extra = await OriginalTitleReleases(radarr, "movie", (string?)movie["originalTitle"], (string?)movie["title"], null, null, (int?)movie["year"], found, ct).ConfigureAwait(false);
        var filter = new ReleaseFilter(Cfg);
        var (releases, early) = filter.Apply(found.Concat(extra), "movie", home, job.Request.AllowSd);
        LogSearch(job, "Radarr", raw.Count + extra.Count, releases.Count, filter, early);
        MarkOverLimit(job, releases);
        await MarkPrivateTrackers(radarr, releases, ct).ConfigureAwait(false);
        await CheckLiveSeeds(releases, ct).ConfigureAwait(false);
        Remember(job, releases);
        var unavailable = await UnavailableIndexers(radarr, ct).ConfigureAwait(false);
        return new { title = (string?)movie["title"], year = (int?)movie["year"], arrId = job.ArrId, droppedEarly = early, dropped = filter.Dropped, unavailableIndexers = unavailable, releases };
    }

    private async Task<object> SearchTv(SearchJob job, int timeout, CancellationToken ct)
    {
        var sonarr = Sonarr;
        var r = job.Request;
        var series = await EnsureSeries(sonarr, r.TvdbId!.Value, ct).ConfigureAwait(false);
        var seriesId = (int)series["id"]!;
        job.SeriesId = seriesId;
        string path;
        if (r.Type == "episode")
        {
            var ep = await FindEpisode(sonarr, seriesId, r.Season!.Value, r.Episode!.Value, ct).ConfigureAwait(false);
            job.ArrId = (int)ep["id"]!;
            path = $"/release?episodeId={job.ArrId}";
        }
        else
        {
            job.ArrId = seriesId;
            path = $"/release?seriesId={seriesId}&seasonNumber={r.Season}";
        }

        var raw = await sonarr.Get(path, ct, timeout).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        if (raw.Count == 0)
        {
            await RequireActiveIndexers(sonarr, false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(Cfg.ProwlarrUrl) && !string.IsNullOrWhiteSpace(Cfg.ProwlarrApiKey))
            {
                // Its indexers come from Prowlarr, which may have disabled them before the *arr notices.
                await RequireActiveIndexers(Prowlarr, true, ct).ConfigureAwait(false);
            }
        }

        var found = raw.Where(x => x is not null).Select(x => ArrRelease.FromJson(x!)).ToList();
        var original = await SeriesOriginalTitle(series, ct).ConfigureAwait(false);
        var extra = await OriginalTitleReleases(sonarr, r.Type, original, (string?)series["title"], r.Season, r.Episode, null, found, ct).ConfigureAwait(false);
        var filter = new ReleaseFilter(Cfg);
        var (releases, early) = filter.Apply(found.Concat(extra), r.Type, null, r.AllowSd);
        LogSearch(job, "Sonarr", raw.Count + extra.Count, releases.Count, filter, early);
        if (job.Limit is not null && r.Type == "season")
        {
            job.SeasonEpisodes = await SeasonEpisodeCount(sonarr, series, seriesId, r.Season!.Value, ct).ConfigureAwait(false);
        }

        MarkOverLimit(job, releases);
        await MarkPrivateTrackers(sonarr, releases, ct).ConfigureAwait(false);
        await CheckLiveSeeds(releases, ct).ConfigureAwait(false);
        Remember(job, releases);
        var unavailable = await UnavailableIndexers(sonarr, ct).ConfigureAwait(false);
        return new { title = (string?)series["title"], year = (int?)series["year"], arrId = job.ArrId, droppedEarly = early, dropped = filter.Dropped, unavailableIndexers = unavailable, releases };
    }

    /// <summary>
    /// After an empty search: throws when the service has no indexer it can search with, so the app
    /// can say so instead of "nothing found" (spec 3.2). Radarr/Sonarr: interactive search on;
    /// Prowlarr: enabled; both: not disabled after failures.
    /// </summary>
    private static async Task RequireActiveIndexers(ArrClient arr, bool prowlarr, CancellationToken ct)
    {
        var indexers = await arr.Get("/indexer", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        JsonArray status;
        string? failing = null;
        try
        {
            status = await arr.Get("/indexerstatus", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        }
        catch (UpstreamException e) when (e.Message.Contains("HTTP 404", StringComparison.Ordinal))
        {
            // Radarr 6 / Sonarr 4 have no /indexerstatus; their health check says when every
            // indexer is unavailable after failures.
            status = new JsonArray();
            var health = await arr.Get("/health", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            static bool AllFailing(JsonNode h)
            {
                var source = (string?)h["source"] ?? string.Empty;
                return (string?)h["type"] == "error"
                    && (source.StartsWith("IndexerStatus", StringComparison.Ordinal) || source.StartsWith("IndexerLongTermStatus", StringComparison.Ordinal));
            }

            failing = health.Where(h => h is not null && AllFailing(h!))
                .Select(h => (string?)h!["message"]).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
        }

        var why = NoActiveIndexers(arr.Name, indexers, status, prowlarr, DateTimeOffset.UtcNow, failing);
        if (why is not null)
        {
            throw new NoIndexersException(why);
        }
    }

    /// <summary>Null when at least one indexer can search, else the reason for the app.</summary>
    internal static string? NoActiveIndexers(string service, JsonArray indexers, JsonArray status, bool prowlarr, DateTimeOffset now, string? healthFailing = null)
    {
        var disabledTill = status.Where(x => x is not null)
            .Select(x => (Id: (int?)x!["indexerId"] ?? 0, Till: DateTimeOffset.TryParse((string?)x["disabledTill"], out var t) ? t : (DateTimeOffset?)null))
            .Where(x => x.Till > now).ToDictionary(x => x.Id, x => x.Till!.Value);
        var on = indexers.Where(x => x is not null && ((bool?)x[prowlarr ? "enable" : "enableInteractiveSearch"] ?? false)).Select(x => (int?)x!["id"] ?? 0).ToList();
        if (on.Count > 0 && healthFailing is not null)
        {
            return $"{service} has no active indexers: {healthFailing}";
        }

        if (on.Any(id => !disabledTill.ContainsKey(id)))
        {
            return null;
        }

        if (indexers.Count == 0)
        {
            return $"{service} has no indexers";
        }

        if (on.Count == 0)
        {
            return $"{service} has no active indexers: every indexer is switched off for searches";
        }

        var until = on.Select(id => disabledTill[id]).Min();
        return $"{service} has no active indexers: {on.Count} disabled until {until:HH:mm} UTC after failures";
    }

    /// <summary>
    /// Spec 3.2: indexers that are switched off after failures - from Radarr's/Sonarr's health
    /// check and from Prowlarr's own block list (Prowlarr can disable one before the *arr notices).
    /// Best effort: a failed lookup gives an empty list, never a failed search.
    /// </summary>
    private async Task<List<string>> UnavailableIndexers(ArrClient? arr, CancellationToken ct)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (arr is not null)
            {
                foreach (var h in await arr.Get("/health", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                {
                    var source = (string?)h?["source"] ?? string.Empty;
                    if (source.StartsWith("IndexerStatus", StringComparison.Ordinal) || source.StartsWith("IndexerLongTermStatus", StringComparison.Ordinal))
                    {
                        names.UnionWith(NamesFromHealth((string?)h!["message"]));
                    }
                }
            }

            var c = Cfg;
            if (!string.IsNullOrWhiteSpace(c.ProwlarrUrl) && !string.IsNullOrWhiteSpace(c.ProwlarrApiKey))
            {
                var now = DateTimeOffset.UtcNow;
                var blocked = (await Prowlarr.Get("/indexerstatus", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                    .Where(s => DateTimeOffset.TryParse((string?)s?["disabledTill"], out var t) && t > now)
                    .Select(s => (int?)s!["indexerId"] ?? 0).ToHashSet();
                if (blocked.Count > 0)
                {
                    foreach (var i in await Prowlarr.Get("/indexer", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                    {
                        if (blocked.Contains((int?)i?["id"] ?? 0) && (string?)i!["name"] is { Length: > 0 } n)
                        {
                            names.Add(n);
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is UpstreamException or NotConfiguredException)
        {
            _log.LogDebug("Tortugarr: could not read which indexers are unavailable: {Message}", e.Message);
        }

        return names.ToList();
    }

    /// <summary>"Indexers unavailable due to failures[ for more than 6 hours]: A (Prowlarr), B (Prowlarr)" -> A, B.</summary>
    internal static IEnumerable<string> NamesFromHealth(string? message)
    {
        var colon = message?.IndexOf(':') ?? -1;
        if (message is null || colon < 0)
        {
            return Array.Empty<string>();
        }

        return message[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.EndsWith(" (Prowlarr)", StringComparison.Ordinal) ? n[..^" (Prowlarr)".Length] : n)
            .Where(n => n.Length > 0);
    }

    /// <summary>One line per search: what the *arr returned, what the filters kept and dropped, and the time.</summary>
    private void LogSearch(SearchJob job, string arr, int raw, int kept, ReleaseFilter filter, int early)
    {
        var r = job.Request;
        var what = r.Type == "movie" ? $"movie tmdb={r.TmdbId}" : $"{r.Type} tvdb={r.TvdbId} S{r.Season:00}" + (r.Type == "episode" ? $"E{r.Episode:00}" : string.Empty);
        _log.LogInformation("Tortugarr search {What}: {Arr} {Raw} release(s), kept {Kept}, dropped: {Dropped}; droppedEarly {Early}; {Seconds:0} s",
            what, arr, raw, kept, filter.DroppedText(), early, (DateTimeOffset.UtcNow - job.Started).TotalSeconds);
    }

    /// <summary>A limited user sees files over the size limit greyed out with the reason (never grabbable).</summary>
    private static void MarkOverLimit(SearchJob job, List<ReleaseDto> releases)
    {
        if (job.Limit is null)
        {
            return;
        }

        foreach (var x in releases)
        {
            if (UserLimitService.SizeProblem(job.Limit, job.Request.Type, x.Size, job.SeasonEpisodes) is string why)
            {
                x.OverLimit = true;
                x.Approved = false;
                x.Recommended = false;
                x.Rejections.Insert(0, why);
            }
        }
    }

    /// <summary>Episodes in a season, from the series' statistics or else Sonarr's episode list.</summary>
    private static async Task<int> SeasonEpisodeCount(ArrClient sonarr, JsonNode series, int seriesId, int season, CancellationToken ct)
    {
        var stats = (series["seasons"] as JsonArray)?
            .FirstOrDefault(x => (int?)x?["seasonNumber"] == season)?["statistics"];
        if ((int?)stats?["totalEpisodeCount"] is int n && n > 0)
        {
            return n;
        }

        var episodes = await sonarr.Get($"/episode?seriesId={seriesId}&seasonNumber={season}", ct).ConfigureAwait(false) as JsonArray;
        return episodes?.Count ?? 0;
    }

    // ------------------------------------------------------------------ original title (2026-12-03)

    /// <summary>
    /// Releases Prowlarr finds under the original title that the arr's own search missed
    /// (OriginalTitleSearch). Empty when the original title is the same, Prowlarr is not set, or
    /// anything fails: the arr's own results always stand.
    /// </summary>
    private async Task<List<ArrRelease>> OriginalTitleReleases(ArrClient arr, string kind, string? original, string? title,
        int? season, int? episode, int? year, List<ArrRelease> already, CancellationToken ct)
    {
        var queries = OriginalTitleSearch.QueriesFor(original, title, kind, season, episode);
        var query = string.Join(" | ", queries);
        if (queries.Count == 0 || string.IsNullOrWhiteSpace(Cfg.ProwlarrUrl) || string.IsNullOrWhiteSpace(Cfg.ProwlarrApiKey))
        {
            return new List<ArrRelease>();
        }

        try
        {
            var arrIndexers = await arr.Get("/indexer", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            var searchable = new JsonArray(arrIndexers
                .Where(i => i is not null && (bool?)i["enableInteractiveSearch"] != false)
                .Select(i => i!.DeepClone()).ToArray());
            var indexers = OriginalTitleSearch.ArrIndexersByProwlarrId(searchable);
            if (indexers.Count == 0)
            {
                return new List<ArrRelease>();
            }

            var profiles = await arr.Get("/releaseprofile", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            var category = kind == "movie" ? OriginalTitleSearch.MovieCategory : OriginalTitleSearch.TvCategory;
            var ids = string.Join(string.Empty, indexers.Keys.Select(k => $"&indexerIds={k}"));
            var answers = await Task.WhenAll(queries.Select(q =>
                Prowlarr.Get($"/search?query={Uri.EscapeDataString(q)}&type=search&categories={category}{ids}", ct, 90))).ConfigureAwait(false);
            var results = answers.OfType<JsonArray>().SelectMany(a => a).ToList();
            var arrBase = OriginalTitleSearch.ProwlarrBaseOf(arrIndexers);
            string ForArr(string link) => OriginalTitleSearch.ForArr(link, Cfg.ProwlarrUrl, arrBase);
            var seen = already.Select(a => (a.IndexerId, a.Title.ToLowerInvariant())).ToHashSet();
            var list = results
                .Where(n => n is not null)
                .Select(n => OriginalTitleSearch.FromProwlarr(n!, indexers, profiles, ForArr))
                .OfType<ArrRelease>()
                .Where(x => OriginalTitleSearch.Matches(x.Title, original!, kind, season, episode, year))
                .Where(x => seen.Add((x.IndexerId, x.Title.ToLowerInvariant())))
                .ToList();
            _log.LogInformation("Tortugarr: original title {Query}: Prowlarr {Found}, kept {Kept}", query, results.Count, list.Count);
            return list;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Tortugarr: original-title search {Query} skipped: {Message}", query, e.Message);
            return new List<ArrRelease>();
        }
    }

    /// <summary>The series' original title from Seerr (TMDB's originalName); null without Seerr or a TMDB id.</summary>
    private async Task<string?> SeriesOriginalTitle(JsonNode series, CancellationToken ct)
    {
        if ((int?)series["tmdbId"] is not int tmdb || tmdb <= 0
            || string.IsNullOrWhiteSpace(Cfg.SeerrUrl) || string.IsNullOrWhiteSpace(Cfg.SeerrApiKey))
        {
            return null;
        }

        try
        {
            var tv = await Seerr.Get($"/tv/{tmdb}", ct).ConfigureAwait(false);
            return (string?)tv?["originalName"];
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug(e, "Tortugarr: no original title from Seerr for TMDB {Id}", tmdb);
            return null;
        }
    }

    /// <summary>
    /// Hands a release found under the original title to the arr with the title's id (POST
    /// /release/push); the arr takes it only when its own rules approve.
    /// </summary>
    private async Task PushGrab(ArrClient arr, SearchJob job, ReleaseDto shown, CancellationToken ct)
    {
        var id = job.IsMovie ? job.ArrId : job.SeriesId;
        await MonitorForPush(arr, job, shown, id, ct).ConfigureAwait(false);
        var answer = await arr.Post("/release/push", OriginalTitleSearch.PushBody(shown, job.IsMovie, id), ct, 60).ConfigureAwait(false);
        var decision = answer is JsonArray a ? a.FirstOrDefault() : answer;
        if ((bool?)decision?["approved"] != true)
        {
            var why = (decision?["rejections"] as JsonArray)?.Select(x => x is JsonObject o ? (string?)o["reason"] : x?.ToString())
                .Where(x => !string.IsNullOrWhiteSpace(x)) ?? Enumerable.Empty<string?>();
            throw new ArgumentException($"{arr.Name} did not take it: {string.Join("; ", why)}");
        }
    }

    /// <summary>
    /// A pushed release is not a search, so the arr takes it only for a monitored title: the movie,
    /// or the series and the episodes the release brings (the whole season for a pack). 2026-12-03:
    /// Norsemen was not monitored, and its tracker had only season packs.
    /// </summary>
    private async Task MonitorForPush(ArrClient arr, SearchJob job, ReleaseDto shown, int id, CancellationToken ct)
    {
        var title = await arr.Get(job.IsMovie ? $"/movie/{id}" : $"/series/{id}", ct).ConfigureAwait(false);
        if (title is JsonObject t && (bool?)t["monitored"] != true)
        {
            t["monitored"] = true;
            await arr.Put(job.IsMovie ? $"/movie/{id}" : $"/series/{id}", t, ct).ConfigureAwait(false);
        }

        if (job.IsMovie)
        {
            return;
        }

        var season = OriginalTitleSearch.PackSeason(shown.Title);
        var episodes = season is int s
            ? (await arr.Get($"/episode?seriesId={id}&seasonNumber={s}", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray())
                .Select(e => (int?)e?["id"]).OfType<int>().ToList()
            : job.Request.Type == "episode" ? new List<int> { job.ArrId } : new List<int>();
        if (episodes.Count > 0)
        {
            await arr.Put("/episode/monitor", new JsonObject
            {
                ["episodeIds"] = new JsonArray(episodes.Select(e => (JsonNode)e).ToArray()),
                ["monitored"] = true,
            }, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ private trackers (2026-12-03)

    /// <summary>
    /// Sets <see cref="ReleaseDto.PrivateTracker"/> on releases from an indexer Prowlarr calls
    /// private. Without Prowlarr, or when it cannot be asked, nothing is marked: the search
    /// itself never fails over this.
    /// </summary>
    private async Task MarkPrivateTrackers(ArrClient arr, List<ReleaseDto> releases, CancellationToken ct)
    {
        if (releases.Count == 0 || string.IsNullOrWhiteSpace(Cfg.ProwlarrUrl) || string.IsNullOrWhiteSpace(Cfg.ProwlarrApiKey))
        {
            return;
        }

        try
        {
            var arrIndexers = await arr.Get("/indexer", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            var prowlarrIndexers = await Prowlarr.Get("/indexer", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
            var ids = PrivateArrIndexerIds(arrIndexers, prowlarrIndexers);
            foreach (var r in releases)
            {
                r.PrivateTracker = ids.Contains(r.IndexerId);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "Tortugarr: private trackers not marked");
        }
    }

    /// <summary>
    /// The Radarr/Sonarr indexer ids whose Prowlarr indexer is private. Prowlarr syncs each of its
    /// indexers with a base URL that ends in the Prowlarr indexer id (http://prowlarr:9696/11/).
    /// </summary>
    internal static HashSet<int> PrivateArrIndexerIds(JsonArray arrIndexers, JsonArray prowlarrIndexers)
    {
        var privateProwlarr = prowlarrIndexers
            .Where(p => p is not null && string.Equals((string?)p!["privacy"], "private", StringComparison.OrdinalIgnoreCase))
            .Select(p => (int?)p!["id"])
            .OfType<int>()
            .ToHashSet();
        var ids = new HashSet<int>();
        foreach (var a in arrIndexers)
        {
            if (a?["fields"] is not JsonArray fields || (int?)a["id"] is not int arrId)
            {
                continue;
            }

            var baseUrl = fields.FirstOrDefault(f => (string?)f?["name"] == "baseUrl")?["value"]?.ToString();
            var m = baseUrl is null ? null : ProwlarrIdInUrl.Match(baseUrl);
            if (m is { Success: true } && int.TryParse(m.Groups[1].Value, out var prowlarrId) && privateProwlarr.Contains(prowlarrId))
            {
                ids.Add(arrId);
            }
        }

        return ids;
    }

    private static readonly Regex ProwlarrIdInUrl = new(@"/(\d+)/?$", RegexOptions.Compiled);

    // ------------------------------------------------------------------ live seeders (2026-11-07)

    private static bool IsUsenet(string protocol) => string.Equals(protocol, "usenet", StringComparison.OrdinalIgnoreCase);

    /// <summary>Live seeders for the torrents in a search, dead ones last (order kept otherwise).</summary>
    private async Task CheckLiveSeeds(List<ReleaseDto> releases, CancellationToken ct)
    {
        var live = await LiveAnswers(releases.Where(r => !IsUsenet(r.Protocol)).Select(r => (r.InfoHash, r.MagnetUrl)), ct).ConfigureAwait(false);
        ApplyLive(releases, live);
    }

    internal static void ApplyLive(List<ReleaseDto> releases, IReadOnlyDictionary<string, LiveSeedCheck.Answer> live)
    {
        if (live.Count == 0)
        {
            return;
        }

        foreach (var r in releases)
        {
            (r.LiveSeeders, r.Dead) = LiveOf(live, r.InfoHash, r.MagnetUrl, r.Title, r.Indexer);
        }

        var ordered = releases.OrderBy(r => r.Dead).ToList(); // OrderBy is stable
        releases.Clear();
        releases.AddRange(ordered);
    }

    /// <summary>
    /// What the trackers said about one release. Dead: its own trackers answered 0 seeders, or
    /// an old RARBG release (the site closed in 2023, its trackers are gone) with none anywhere.
    /// </summary>
    internal static (int? Live, bool Dead) LiveOf(IReadOnlyDictionary<string, LiveSeedCheck.Answer> live, string infoHash, string magnet, string title, string indexer)
    {
        var hash = LiveSeedCheck.HashOf(infoHash, magnet);
        if (hash is null || !live.TryGetValue(hash, out var a))
        {
            return (null, false);
        }

        var rarbg = Regex.IsMatch(title, @"[-.\[ ]rarbg\b", RegexOptions.IgnoreCase) || indexer.Contains("rarbg", StringComparison.OrdinalIgnoreCase);
        return (a.Seeders, a.Seeders == 0 && (a.OwnTrackerAnswered || rarbg));
    }

    private async Task<IReadOnlyDictionary<string, LiveSeedCheck.Answer>> LiveAnswers(IEnumerable<(string InfoHash, string Magnet)> torrents, CancellationToken ct)
    {
        if (!Cfg.LiveSeedCheck)
        {
            return new Dictionary<string, LiveSeedCheck.Answer>();
        }

        var items = torrents
            .Select(t => (Hash: LiveSeedCheck.HashOf(t.InfoHash, t.Magnet), t.Magnet))
            .Where(t => t.Hash is not null)
            .GroupBy(t => t.Hash!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new LiveSeedCheck.Item(g.Key, g.SelectMany(t => LiveSeedCheck.TrackersOf(t.Magnet)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
        try
        {
            return await new LiveSeedCheck(Http, _log).CheckAsync(items, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug(e, "Tortugarr live seed check skipped");
            return new Dictionary<string, LiveSeedCheck.Answer>();
        }
    }

    private static void Remember(SearchJob job, List<ReleaseDto> releases)
    {
        foreach (var x in releases)
        {
            job.Shown[$"{x.Guid}|{x.IndexerId}"] = x;
        }
    }

    // ------------------------------------------------------------------ adult library (spec 3.9)

    private void RequireAdult()
    {
        if (!AdultReady(Cfg))
        {
            throw new FeatureOffException("the adult library is switched off on this server");
        }
    }

    public async Task<SearchJob> StartAdultSearch(Guid userId, string query)
    {
        RequireAdult();
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("query is empty");
        }

        await _adultLibrary.EnsureAsync().ConfigureAwait(false);
        Cleanup();
        var req = new SearchRequest { Type = "adult", Query = query.Trim() };
        var running = _jobs.Values.FirstOrDefault(j => j.UserId == userId && j.Request.Key == req.Key && j.Status == "running");
        if (running is not null)
        {
            return running;
        }

        var job = new SearchJob { UserId = userId, Request = req };
        _jobs[job.Id] = job;
        _ = Task.Run(() => RunAdultSearch(job));
        return job;
    }

    private async Task RunAdultSearch(SearchJob job)
    {
        var timeout = Math.Max(30, Cfg.SearchTimeoutSeconds);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        try
        {
            var prowlarr = Prowlarr;
            var cats = string.Concat(Cfg.AdultCategories.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(c => "&categories=" + c.Trim()));
            var all = new List<ArrRelease>();
            foreach (var q in ReleaseFilter.AdultQueries(job.Request.Query))
            {
                var res = await prowlarr.Get($"/search?query={Uri.EscapeDataString(q)}&type=search&limit=100{cats}", cts.Token, timeout).ConfigureAwait(false);
                all.AddRange((res as JsonArray ?? new JsonArray()).Where(x => x is not null).Select(x => ArrRelease.FromJson(x!)));
            }

            if (all.Count == 0)
            {
                await RequireActiveIndexers(prowlarr, true, cts.Token).ConfigureAwait(false);
            }

            var ranked = new ReleaseFilter(Cfg).AdultMerge(job.Request.Query, all);
            var live = await LiveAnswers(ranked.Select(x => x.Release).Where(x => !IsUsenet(x.Protocol)).Select(x => (x.InfoHash, x.MagnetUrl)), cts.Token).ConfigureAwait(false);
            _log.LogInformation("Tortugarr adult search: Prowlarr {Raw} release(s), kept {Kept}; {Seconds:0} s",
                all.Count, ranked.Count, (DateTimeOffset.UtcNow - job.Started).TotalSeconds);
            var releases = ranked.Select(x =>
            {
                var (liveSeeders, dead) = LiveOf(live, x.Release.InfoHash, x.Release.MagnetUrl, x.Release.Title, x.Release.Indexer);
                return new
                {
                    guid = x.Release.Guid, indexerId = x.Release.IndexerId, indexer = x.Release.Indexer, title = x.Release.Title,
                    size = x.Release.Size, seeders = x.Release.Seeders, leechers = x.Release.Leechers,
                    publishDate = x.Release.PublishDate, matchedWords = x.MatchedWords, liveSeeders, dead,
                };
            }).OrderBy(x => x.dead).ToList(); // stable: the ranking stays, dead ones go last
            foreach (var x in ranked)
            {
                job.AdultShown[$"{x.Release.Guid}|{x.Release.IndexerId}"] = x.Release;
            }

            job.Result = new { query = job.Request.Query, unavailableIndexers = await UnavailableIndexers(null, cts.Token).ConfigureAwait(false), releases };
            job.Status = "done";
        }
        catch (OperationCanceledException)
        {
            job.Status = "failed";
            job.ErrorCode = "timeout";
            job.ErrorMessage = $"the search took longer than {timeout} s";
        }
        catch (Exception e) when (e is UpstreamException or NotConfiguredException or NoIndexersException)
        {
            job.Status = "failed";
            job.ErrorCode = e switch { NotConfiguredException => "not_configured", NoIndexersException => "no_indexers", _ => "upstream_failed" };
            job.ErrorMessage = e.Message;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Tortugarr adult search failed");
            job.Status = "failed";
            job.ErrorCode = "upstream_failed";
            job.ErrorMessage = e.Message;
        }
        finally
        {
            job.Finished = DateTimeOffset.UtcNow;
        }
    }

    public sealed class AdultGrabRequest
    {
        public string SearchId { get; set; } = string.Empty;

        public string Guid { get; set; } = string.Empty;

        public int IndexerId { get; set; }
    }

    /// <summary>The adult folder to fill (<see cref="FillFirst"/>), as qBittorrent writes it. A
    /// folder Jellyfin cannot see (not mounted) is skipped; with none visible, the first one.</summary>
    internal static string AdultSaveFolder(List<(string Client, string Local)> folders, Func<string, long?> free, long need = 0, long floor = 0) =>
        DownloadRootToFill(folders.Select(f => (f.Client, f.Local)), free, need, floor)?.Remote ?? folders[0].Client;

    /// <summary>Only a release shown in that search; straight to qBittorrent (no *arr).</summary>
    public async Task<object> AdultGrab(Guid userId, AdultGrabRequest g, CancellationToken ct)
    {
        RequireAdult();
        var job = GetJob(userId, g.SearchId);
        if (job is null || job.Request.Type != "adult" || !job.AdultShown.TryGetValue($"{g.Guid}|{g.IndexerId}", out var rel))
        {
            throw new SearchExpiredException();
        }

        var url = !string.IsNullOrWhiteSpace(rel.MagnetUrl) ? rel.MagnetUrl : rel.DownloadUrl;
        var qbit = Qbit;
        var before = (await qbit.List(Cfg.AdultCategory, ct).ConfigureAwait(false)).Select(t => (string?)t?["hash"]).ToHashSet();
        var savePath = AdultSaveFolder(AdultLibraryService.Folders(Cfg), FreeBytes, rel.Size, Cfg.FillFloorBytes);
        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            await qbit.Add(url, Cfg.AdultCategory, savePath, ct).ConfigureAwait(false);
        }
        else
        {
            // Prowlarr's link (http://prowlarr:9696/...?apikey=) works only inside Docker: a
            // qBittorrent on Windows could not open it, and showed the key in its error
            // (2026-10-21). The plugin fetches the .torrent (or the magnet it redirects to).
            var (torrent, magnet) = await FetchTorrent(url, ct).ConfigureAwait(false);
            if (magnet is not null)
            {
                await qbit.Add(magnet, Cfg.AdultCategory, savePath, ct).ConfigureAwait(false);
            }
            else
            {
                await qbit.AddFile(torrent!, Cfg.AdultCategory, savePath, ct).ConfigureAwait(false);
            }
        }
        string? hash = null;
        for (var i = 0; i < 15 && hash is null; i++)
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            hash = (await qbit.List(Cfg.AdultCategory, ct).ConfigureAwait(false)).Select(t => (string?)t?["hash"]).FirstOrDefault(h => h is not null && !before.Contains(h));
        }

        if (hash is not null)
        {
            _ = Task.Run(() => ScanWhenDone(hash), CancellationToken.None);
        }

        return new { downloadId = hash?.ToUpperInvariant(), title = rel.Title };
    }

    /// <summary>The .torrent behind an indexer link, or the magnet the link redirects to.</summary>
    private async Task<(byte[]? Torrent, string? Magnet)> FetchTorrent(string url, CancellationToken ct)
    {
        var next = url;
        for (var hop = 0; hop < 5; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, next);
            using var res = await _httpFactory.CreateClient("tortugarr-noredirect").SendAsync(req, ct).ConfigureAwait(false);
            var location = res.Headers.Location?.ToString();
            if ((int)res.StatusCode is >= 300 and < 400 && location is not null)
            {
                if (location.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    return (null, location);
                }

                next = new Uri(new Uri(next), location).ToString();
                continue;
            }

            if (!res.IsSuccessStatusCode)
            {
                throw new UpstreamException("Prowlarr", $"the release could not be fetched (HTTP {(int)res.StatusCode})");
            }

            return (await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), null);
        }

        throw new UpstreamException("Prowlarr", "too many redirects for the release");
    }

    /// <summary>
    /// Waits for the adult download to finish, then scans the adult library. Polls only this one
    /// torrent, and gives up after a day; a restart is covered by the start-up scan.
    /// </summary>
    private async Task ScanWhenDone(string hash)
    {
        var until = DateTime.UtcNow.AddDays(1);
        while (DateTime.UtcNow < until)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                var t = (await Qbit.List(Cfg.AdultCategory, CancellationToken.None).ConfigureAwait(false))
                    .FirstOrDefault(x => string.Equals((string?)x?["hash"], hash, StringComparison.OrdinalIgnoreCase));
                if (t is null)
                {
                    return; // removed before it finished
                }

                if (((double?)t["progress"] ?? 0) >= 1)
                {
                    await _adultLibrary.RescanAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Tortugarr: waiting for an adult download failed; retrying");
            }
        }
    }

    private async Task<List<object>> AdultDownloads(CancellationToken ct)
    {
        var items = new List<object>();
        if (!AdultReady(Cfg))
        {
            return items;
        }

        foreach (var t in await Qbit.List(Cfg.AdultCategory, ct).ConfigureAwait(false))
        {
            if (t is null)
            {
                continue;
            }

            var state = ((string?)t["state"] ?? string.Empty).ToLowerInvariant();
            var progress = (double?)t["progress"] ?? 0;
            items.Add(new
            {
                downloadId = ((string?)t["hash"])?.ToUpperInvariant(),
                kind = "adult",
                title = (string?)t["name"],
                tmdbId = (int?)null, tvdbId = (int?)null, season = (int?)null, episode = (int?)null,
                status = state.Contains("error", StringComparison.Ordinal) || state == "missingfiles" ? "failed"
                    : state.StartsWith("paused", StringComparison.Ordinal) || state.StartsWith("stopped", StringComparison.Ordinal) ? (progress >= 1 ? "completed" : "paused")
                    : progress >= 1 ? "completed"
                    : state.Contains("queued", StringComparison.Ordinal) ? "queued" : "downloading",
                progress = Math.Round(progress, 3),
                sizeLeft = (long?)t["amount_left"] ?? 0,
                etaSeconds = (long?)t["eta"] is long eta && eta < 8640000 ? eta : (long?)null,
                messages = new List<string>(),
            });
        }

        return items;
    }

    private async Task<bool> IsAdultDownload(string hash, CancellationToken ct) =>
        AdultReady(Cfg) && (await Qbit.List(Cfg.AdultCategory, ct).ConfigureAwait(false))
            .Any(t => string.Equals((string?)t?["hash"], hash, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ adding titles (spec 3.2)

    /// <summary>A movie missing in Radarr is added monitored, without a search - as the app does.</summary>
    private async Task<JsonNode> EnsureMovie(ArrClient radarr, int tmdbId, CancellationToken ct)
    {
        if (await radarr.Get($"/movie?tmdbId={tmdbId}", ct).ConfigureAwait(false) is JsonArray { Count: > 0 } have)
        {
            return have[0]!;
        }

        var found = await radarr.Get($"/movie/lookup/tmdb?tmdbId={tmdbId}", ct).ConfigureAwait(false)
                    ?? throw new UpstreamException("Radarr", $"no movie with TMDB id {tmdbId}");
        var body = found.DeepClone().AsObject();
        body["qualityProfileId"] = await DefaultProfile(radarr, ct).ConfigureAwait(false);
        body["rootFolderPath"] = await RootToFill(radarr, ct, IsDocumentary(found)).ConfigureAwait(false);
        body["monitored"] = true;
        body["minimumAvailability"] = "released";
        body["addOptions"] = new JsonObject { ["searchForMovie"] = false, ["monitor"] = "movieOnly" };
        return await AddWithFreeFolder(radarr, "/movie", body, $"tmdbid-{tmdbId}", ct).ConfigureAwait(false)
               ?? throw new UpstreamException("Radarr", "adding the movie failed");
    }

    /// <summary>Radarr's/Sonarr's answer when the title's folder already belongs to another title.</summary>
    internal static bool IsFolderTaken(Exception e) =>
        e is UpstreamException && (e.Message.Contains("PathValidator", StringComparison.Ordinal)
            || e.Message.Contains("is already configured for an existing", StringComparison.OrdinalIgnoreCase));

    /// <summary>The lookup's folder name, else "Title (Year)" without characters a folder cannot hold.</summary>
    internal static string FolderName(JsonObject lookup)
    {
        var folder = (string?)lookup["folder"];
        if (string.IsNullOrWhiteSpace(folder))
        {
            var year = (int?)lookup["year"] ?? 0;
            folder = year > 0 ? $"{(string?)lookup["title"]} ({year})" : (string?)lookup["title"] ?? "Untitled";
        }

        return string.Concat(folder.Split(Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|' }).ToArray())).Trim();
    }

    /// <summary>The folder for a title whose plain "Title (Year)" folder is taken; Jellyfin reads the id tag.</summary>
    internal static string TaggedFolder(string root, string folder, string idTag) =>
        $"{root.TrimEnd('/')}/{folder} [{idTag}]";

    /// <summary>
    /// Adds a title; when its folder is taken by another title of the same name and year (2026-11-08:
    /// a mockbuster "The Odyssey (2026)" next to Nolan's), it goes to "Title (Year) [tmdbid-N]".
    /// </summary>
    private static async Task<JsonNode?> AddWithFreeFolder(ArrClient arr, string path, JsonObject body, string idTag, CancellationToken ct)
    {
        try
        {
            return await arr.Post(path, body, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsFolderTaken(e) && body["rootFolderPath"] is not null)
        {
            var retry = body.DeepClone().AsObject();
            retry["path"] = TaggedFolder((string)retry["rootFolderPath"]!, FolderName(retry), idTag);
            retry.Remove("rootFolderPath");
            return await arr.Post(path, retry, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A series missing in Sonarr is added unmonitored, without a search - as the app does.</summary>
    internal async Task<JsonNode> EnsureSeries(ArrClient sonarr, int tvdbId, CancellationToken ct)
    {
        if (await sonarr.Get($"/series?tvdbId={tvdbId}", ct).ConfigureAwait(false) is JsonArray { Count: > 0 } have)
        {
            return have[0]!;
        }

        var found = (await sonarr.Get($"/series/lookup?term=tvdb:{tvdbId}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault()
                    ?? throw new UpstreamException("Sonarr", $"no series with TVDB id {tvdbId}");
        var body = found.DeepClone().AsObject();
        body["qualityProfileId"] = await DefaultProfile(sonarr, ct).ConfigureAwait(false);
        body["rootFolderPath"] = await RootToFill(sonarr, ct).ConfigureAwait(false);
        body["monitored"] = false;
        body["monitorNewItems"] = "none";
        body["seasonFolder"] = true;
        if (body["seasons"] is JsonArray seasons)
        {
            foreach (var s in seasons)
            {
                if (s is JsonObject so)
                {
                    so["monitored"] = false;
                }
            }
        }

        body["addOptions"] = new JsonObject { ["monitor"] = "none", ["searchForMissingEpisodes"] = false, ["searchForCutoffUnmetEpisodes"] = false };
        return await AddWithFreeFolder(sonarr, "/series", body, $"tvdbid-{tvdbId}", ct).ConfigureAwait(false)
               ?? throw new UpstreamException("Sonarr", "adding the series failed");
    }

    private static async Task<JsonNode> FindEpisode(ArrClient sonarr, int seriesId, int season, int episode, CancellationToken ct)
    {
        // A series that was just added gets its episode list a moment later.
        for (var i = 0; i < 20; i++)
        {
            if (await sonarr.Get($"/episode?seriesId={seriesId}&seasonNumber={season}", ct).ConfigureAwait(false) is JsonArray eps)
            {
                var ep = eps.FirstOrDefault(e => (int?)e?["episodeNumber"] == episode);
                if (ep is not null)
                {
                    return ep;
                }
            }

            await Task.Delay(3000, ct).ConfigureAwait(false);
        }

        throw new UpstreamException("Sonarr", $"season {season} episode {episode} not found");
    }

    /// <summary>The installer's default profile is preselected in Sonarr/Radarr; otherwise the first.</summary>
    private static async Task<int> DefaultProfile(ArrClient arr, CancellationToken ct)
    {
        var profiles = await arr.Get("/qualityprofile", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        return PickDefaultProfile(profiles) ?? throw new UpstreamException(arr.Name, "no quality profile");
    }

    /// <summary>The wide 720p-2160p profile when the server has one, else HD-1080p, else the first.</summary>
    internal static int? PickDefaultProfile(JsonArray profiles)
    {
        JsonNode? Named(string name) => profiles.FirstOrDefault(p => (string?)p?["name"] == name);
        var pick = Named("720p-2160p") ?? Named("HD-1080p") ?? profiles.FirstOrDefault();
        return (int?)pick?["id"];
    }

    /// <summary>Whether a quality profile already takes this quality (e.g. "WEBDL-2160p"), also inside groups.</summary>
    internal static bool ProfileAllows(JsonNode? profile, string quality)
    {
        static IEnumerable<JsonNode> Allowed(JsonArray? items) =>
            (items ?? new JsonArray()).Where(i => i is not null && ((bool?)i!["allowed"] ?? false))
                .SelectMany(i => i!["items"] is JsonArray { Count: > 0 } inner ? inner.Where(x => x is not null).Select(x => x!) : new[] { i! });
        return Allowed(profile?["items"] as JsonArray)
            .Any(i => string.Equals((string?)i["quality"]?["name"], quality, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Quality profile by the picked release's tier, as the app does: Ultra-HD/4K/2160p, HD-1080p, HD-720p.</summary>
    private static async Task<int?> ProfileForTier(ArrClient arr, string title, CancellationToken ct)
    {
        var pattern = title.Contains("2160", StringComparison.Ordinal) ? "Ultra-HD|4K|2160p"
            : title.Contains("1080", StringComparison.Ordinal) ? "HD-1080p"
            : title.Contains("720", StringComparison.Ordinal) ? "HD-720p" : null;
        if (pattern is null)
        {
            return null;
        }

        var profiles = await arr.Get("/qualityprofile", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        return (int?)profiles.FirstOrDefault(p => Regex.IsMatch((string?)p?["name"] ?? string.Empty, "^(" + pattern + ")$", RegexOptions.IgnoreCase))?["id"];
    }

    /// <summary>The root folder a new title goes to: the fullest one that still keeps the fill
    /// floor free after <paramref name="need"/> bytes (<see cref="FillFirst"/>). With
    /// <paramref name="roomiest"/> the one with the most free space: a download held for lack of
    /// space must go where there is most room.</summary>
    internal static async Task<string> RootToFill(ArrClient arr, CancellationToken ct, bool documentary = false, long need = 0, bool roomiest = false)
    {
        var roots = await arr.Get("/rootfolder", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        var docs = AllowedRoots(Cfg.DocumentaryRoots);
        var allowed = arr.Name != "Radarr" ? AllowedRoots(Cfg.TvRoots)
            : documentary && docs.Count > 0 ? docs
            : AllowedRoots(Cfg.MovieRoots);
        var titles = await arr.Get(arr.Name == "Radarr" ? "/movie" : "/series", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        return PickRoot(roots, allowed, TitlesPerRoot(titles), need, roomiest ? 0 : Cfg.FillFloorBytes) ?? throw new UpstreamException(arr.Name, "no root folder");
    }

    /// <summary>How many movies or series each root folder holds.</summary>
    internal static Dictionary<string, int> TitlesPerRoot(JsonArray titles)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in titles)
        {
            var root = ((string?)t?["rootFolderPath"] ?? string.Empty).TrimEnd('/');
            if (root.Length > 0)
            {
                counts[root] = counts.GetValueOrDefault(root) + 1;
            }
        }

        return counts;
    }

    /// <summary>A movie TMDB lists as a documentary (Radarr's genres come from TMDB).</summary>
    internal static bool IsDocumentary(JsonNode? movie) =>
        (movie?["genres"] as JsonArray ?? new JsonArray()).Any(g => string.Equals((string?)g, "Documentary", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A movie Radarr just added (Seerr adds to one fixed folder) goes to a documentary folder when
    /// it is a documentary, and nothing else moves: a movie already on disk, or already in a
    /// documentary folder, stays where it is.
    /// </summary>
    public async Task PlaceDocumentaryAsync(int movieId, CancellationToken ct)
    {
        var docs = AllowedRoots(Cfg.DocumentaryRoots);
        if (docs.Count == 0)
        {
            return;
        }

        var radarr = Radarr;
        var movie = await radarr.Get($"/movie/{movieId}", ct).ConfigureAwait(false);
        var root = ((string?)movie?["rootFolderPath"] ?? string.Empty).TrimEnd('/');
        if (movie is null || !IsDocumentary(movie) || docs.Contains(root) || (bool?)movie["hasFile"] == true)
        {
            return;
        }

        var target = await RootToFill(radarr, ct, documentary: true).ConfigureAwait(false);
        await radarr.Put("/movie/editor", new JsonObject
        {
            ["movieIds"] = new JsonArray(movieId),
            ["rootFolderPath"] = target,
            ["moveFiles"] = true,
        }, ct).ConfigureAwait(false);
        _log.LogInformation("Tortugarr: {Title} is a documentary - moved from {From} to {To}", (string?)movie["title"], root, target);
    }

    internal static HashSet<string> AllowedRoots(string list) =>
        list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.TrimEnd('/')).ToHashSet(StringComparer.Ordinal);

    /// <summary>The accessible root to fill (<see cref="FillFirst"/>; with floor 0 the one with
    /// the most free space), among the folders of the right type when the installer named them. A root folder of another type is skipped: on 2026-10-20 a
    /// series folder that was not mounted into Radarr reported the WSL disk's 866 GB and got
    /// three new movies. Folders on one drive have the same free space; the one with the most
    /// titles is the main one, so a movie went to E:\-=MOVIES=- and not E:\-=Dokumentarer=-
    /// (2026-10-21: Fall landed among the documentaries and not in Movies).</summary>
    internal static string? PickRoot(JsonArray roots, HashSet<string> allowed, IReadOnlyDictionary<string, int>? titles = null, long need = 0, long floor = 0)
    {
        var usable = roots
            .Where(r => (bool?)r?["accessible"] != false)
            .Where(r => allowed.Count == 0 || allowed.Contains(((string?)r?["path"] ?? string.Empty).TrimEnd('/')))
            .ToList();
        var i = FillFirst(usable, r => (long?)r?["freeSpace"] ?? 0, need, floor,
            r => titles?.GetValueOrDefault(((string?)r?["path"] ?? string.Empty).TrimEnd('/')) ?? 0);
        return i < 0 ? null : (string?)usable[i]?["path"];
    }

    /// <summary>
    /// Fill the fullest drive first (2026-11-08, the owner's wish): among the places whose free
    /// space is known, the one with the least free space that still keeps <paramref name="floor"/>
    /// bytes free after <paramref name="need"/> bytes; when none can, or the floor is 0, the one with
    /// the most free space. Free space counts in whole GB, so folders on one drive tie and
    /// <paramref name="rank"/> (more is better) decides. -1 when nothing is known.
    /// </summary>
    internal static int FillFirst<T>(IReadOnlyList<T> items, Func<T, long?> free, long need, long floor, Func<T, int>? rank = null)
    {
        var known = items.Select((item, i) => (i, Free: free(item), Rank: rank?.Invoke(item) ?? 0))
            .Where(x => x.Free is not null)
            .Select(x => (x.i, Free: x.Free!.Value, x.Rank))
            .ToList();
        if (known.Count == 0)
        {
            return -1;
        }

        var fits = floor > 0 ? known.Where(x => x.Free - Math.Max(0, need) >= floor).ToList() : new();
        var pick = fits.Count > 0
            ? fits.OrderBy(x => x.Free >> 30).ThenByDescending(x => x.Rank).First()
            : known.OrderByDescending(x => x.Free >> 30).ThenByDescending(x => x.Rank).First();
        return pick.i;
    }

    internal static List<(string Remote, string Local)> ParseDownloadRoots(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('|'))
            .Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
            .Select(p => (p[0], p[1]))
            .ToList();

    /// <summary>The folders a category downloads to: the hidden .incoming folders inside its
    /// libraries when the installer set them up (imports are moves), else the download folders.</summary>
    internal static List<(string Remote, string Local)> RootsFor(string category, Configuration.PluginConfiguration c)
    {
        var kind = category == c.MovieCategory ? "movies" : category == c.TvCategory ? "tv" : null;
        var incoming = kind is null ? new List<(string, string)>() : ParseIncomingRoots(c.IncomingRoots, kind);
        return incoming.Count > 0 ? incoming : ParseDownloadRoots(c.DownloadRoots);
    }

    /// <summary>The .incoming folder inside the library holding <paramref name="titlePath"/>, of any
    /// kind (movies, documentaries, series), or null.</summary>
    internal static (string Remote, string Local)? IncomingForTitle(string text, string titlePath)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            if (p.Length != 3)
            {
                continue;
            }

            var library = p[2].TrimEnd('/');
            library = library.EndsWith("/.incoming", StringComparison.Ordinal) ? library[..^"/.incoming".Length] : library;
            if (titlePath.StartsWith(library + "/", StringComparison.Ordinal))
            {
                return (p[1], p[2]);
            }
        }

        return null;
    }

    /// <summary>
    /// An app grab downloads into the .incoming folder of the library the title lives in (a
    /// documentary into Documentaries, Rocky III into H:'s movies), so the import is a move of
    /// seconds. Left on the drive to fill when that library has no .incoming or no room.
    /// </summary>
    private async Task PointCategoryAtTitleLibrary(ArrClient arr, SearchJob job, long size, CancellationToken ct)
    {
        if (Cfg.DownloadClientType != "qbittorrent" || string.IsNullOrWhiteSpace(Cfg.IncomingRoots))
        {
            return;
        }

        try
        {
            var id = job.ArrId;
            if (job.Request.Type == "episode")
            {
                id = (int?)(await arr.Get($"/episode/{job.ArrId}", ct).ConfigureAwait(false))?["seriesId"] ?? 0;
            }

            var title = await arr.Get(job.IsMovie ? $"/movie/{id}" : $"/series/{id}", ct).ConfigureAwait(false);
            if ((string?)title?["path"] is not string path || IncomingForTitle(Cfg.IncomingRoots, path) is not { } inc)
            {
                return;
            }

            EnsureIncomingFolder(inc.Local);
            if (FreeBytes(inc.Local) is not long free
                || NeedsRoom(free - await PendingOnDriveAsync(inc.Remote, ct).ConfigureAwait(false), size))
            {
                return;
            }

            var category = job.IsMovie ? Cfg.MovieCategory : Cfg.TvCategory;
            var target = CategoryPath(inc.Remote, category);
            EnsureCategoryFolder(inc.Local, category);
            await Qbit.EditCategory(category, target, ct).ConfigureAwait(false);
            LastCategoryPaths[category] = target;
            _log.LogInformation("Download folder for {Category}: {Path} (the title's own library)", category, target);
        }
        catch (Exception e) when (e is UpstreamException or HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning("Could not point the download at the title's library: {Error}", e.Message);
        }
    }

    /// <summary>Creates a library's hidden .incoming folder (with a .ignore so Jellyfin never
    /// lists half-done downloads) when its drive is mounted. Download folders are left alone.</summary>
    internal static void EnsureIncomingFolder(string local)
    {
        if (!local.TrimEnd('/').EndsWith("/.incoming", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var library = Path.GetDirectoryName(local.TrimEnd('/'));
            if (library is null || !Directory.Exists(library) || Directory.Exists(local))
            {
                return;
            }

            Directory.CreateDirectory(local);
            File.WriteAllText(Path.Combine(local, ".ignore"), string.Empty);
        }
        catch (Exception)
        {
            // Not writable here: the folder is simply not chosen (no free space known).
        }
    }

    /// <summary>
    /// Creates the category's folder inside a library's .incoming (for example .incoming/sonarr)
    /// with an empty .keep file in it. Sonarr and Radarr delete empty folders in a library on
    /// every disk scan ("Delete empty folders"), and a category pointed at a folder that is gone
    /// makes them report a remote path mapping error until the first download (2026-11-14).
    /// Only inside a .incoming that exists; a plain download folder is left alone.
    /// </summary>
    internal static void EnsureCategoryFolder(string incomingLocal, string category)
    {
        if (string.IsNullOrWhiteSpace(category)
            || !incomingLocal.TrimEnd('/').EndsWith("/.incoming", StringComparison.Ordinal)
            || !Directory.Exists(incomingLocal))
        {
            return;
        }

        try
        {
            var folder = Path.Combine(incomingLocal, category);
            Directory.CreateDirectory(folder);
            var keep = Path.Combine(folder, ".keep");
            if (!File.Exists(keep))
            {
                File.WriteAllText(keep, string.Empty);
            }
        }
        catch (Exception)
        {
            // Not writable here: the download client creates the folder itself on the first grab.
        }
    }

    internal static List<(string Remote, string Local)> ParseIncomingRoots(string text, string kind) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('|'))
            .Where(p => p.Length == 3 && p[0] == kind && p[1].Length > 0 && p[2].Length > 0)
            .Select(p => (p[1], p[2]))
            .ToList();

    internal static long? FreeBytes(string path)
    {
        try
        {
            return Directory.Exists(path) ? new DriveInfo(path).AvailableFreeSpace : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The download folder to fill (<see cref="FillFirst"/>; with floor 0 the one with
    /// the most free space), as the client writes it, and its free bytes. Null with no usable
    /// folder.</summary>
    internal static (string Remote, long Free)? DownloadRootToFill(IEnumerable<(string Remote, string Local)> roots, Func<string, long?> free, long need = 0, long floor = 0)
    {
        var known = roots.Select(r => (r.Remote, Free: free(r.Local))).Where(r => r.Free is not null).ToList();
        var i = FillFirst(known, r => r.Free, need, floor);
        return i < 0 ? null : (known[i].Remote, known[i].Free!.Value);
    }

    /// <summary>The category's folder on a client path: H:\Downloads\ + radarr -> H:\Downloads\radarr.</summary>
    internal static string CategoryPath(string root, string category)
    {
        var sep = root.Contains('\\') ? "\\" : "/";
        return root.TrimEnd('\\', '/') + sep + category;
    }

    /// <summary>With several download folders (on several drives), point the category at the
    /// one to fill before a grab of <paramref name="size"/> bytes, so the download lands where
    /// there is room.</summary>
    internal async Task PointCategoryAtDriveToFill(string category, long size, CancellationToken ct, bool onlyWhenChanged = false)
    {
        var roots = RootsFor(category, Cfg);
        if (roots.Count < 2 || Cfg.DownloadClientType != "qbittorrent")
        {
            return;
        }

        foreach (var (_, local) in roots)
        {
            EnsureIncomingFolder(local);
        }

        // What is still to come counts as used (2026-11-30: a burst of grabs filled H: because
        // each one saw the free space before the others had written anything).
        var pending = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            var unfinished = (await Qbit.List(category, ct).ConfigureAwait(false))
                .Select(DownloadPlacement.From).OfType<DownloadPlacement.Torrent>().ToList();
            pending = DownloadPlacement.Pending(unfinished, roots.Select(r => CategoryPath(r.Remote, category)).ToList());
        }
        catch (Exception e) when (e is UpstreamException or HttpRequestException)
        {
            _log.LogDebug(e, "Tortugarr: unfinished downloads unknown, free space alone decides");
        }

        var best = DownloadRootToFill(
            roots,
            local => FreeBytes(local) is long free
                ? free - pending.GetValueOrDefault(CategoryPath(roots.First(r => r.Local == local).Remote, category))
                : null,
            size,
            Cfg.FillFloorBytes);
        if (best is null)
        {
            return;
        }

        var path = CategoryPath(best.Value.Remote, category);
        if (onlyWhenChanged && LastCategoryPaths.TryGetValue(category, out var last) && last == path)
        {
            return;
        }

        var bestLocal = roots.FirstOrDefault(r => r.Remote == best.Value.Remote).Local;
        if (bestLocal is not null)
        {
            EnsureCategoryFolder(bestLocal, category);
        }

        try
        {
            await Qbit.EditCategory(category, path, ct).ConfigureAwait(false);
            LastCategoryPaths[category] = path;
            _log.LogInformation("Download folder for {Category}: {Path} ({Free} GB free)", category, path, best.Value.Free / (1L << 30));
        }
        catch (Exception e) when (e is UpstreamException or HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning("Could not point {Category} at {Path}: {Error}", category, path, e.Message);
        }
    }

    /// <summary>The folder each category was last pointed at, so the periodic check only
    /// writes (and logs) a change.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> LastCategoryPaths = new(StringComparer.Ordinal);

    internal static DateTimeOffset? HomeRelease(JsonNode movie)
    {
        var dates = new[] { (string?)movie["digitalRelease"], (string?)movie["physicalRelease"] }
            .Select(s => DateTimeOffset.TryParse(s, out var d) ? d : (DateTimeOffset?)null)
            .Where(d => d is not null).ToList();
        return dates.Count == 0 ? null : dates.Min();
    }

    // ------------------------------------------------------------------ grab (spec 3.3)

    public sealed class GrabRequest
    {
        public string Type { get; set; } = string.Empty;

        public int ArrId { get; set; }

        public string Guid { get; set; } = string.Empty;

        public int IndexerId { get; set; }

        public bool Force { get; set; }
    }

    /// <summary>Grab a release the user was shown. Movies: answers once the movie is in Radarr's queue (up to 60 s).</summary>
    public async Task<object> Grab(Guid userId, GrabRequest g, CancellationToken ct)
    {
        Cleanup();
        var job = _jobs.Values
            .Where(j => j.UserId == userId && j.Status == "done" && j.ArrId == g.ArrId && j.Request.Type == g.Type)
            .OrderByDescending(j => j.Finished)
            .FirstOrDefault(j => j.Shown.ContainsKey($"{g.Guid}|{g.IndexerId}"));
        if (job is null || !job.Shown.TryGetValue($"{g.Guid}|{g.IndexerId}", out var shown))
        {
            throw new SearchExpiredException();
        }

        // The limits of a limited user come first: force never passes them.
        var limit = job.Limit;
        var episodes = UserLimitService.Episodes(job.Request.Type, job.SeasonEpisodes);
        if (limit is not null)
        {
            if (UserLimitService.SizeProblem(limit, job.Request.Type, shown.Size, job.SeasonEpisodes) is string tooBig)
            {
                throw new LimitException("limit_exceeded", tooBig);
            }
        }

        if (!shown.Recommended && !g.Force)
        {
            throw new ArgumentException("this release has soft rejections; send force: true to take it anyway");
        }

        // The weekly count is taken before Radarr/Sonarr is asked, not after: a grab that times out
        // here can still finish there (2026-10-25: qBittorrent was slow, the plugin gave up after
        // 60 s, Radarr grabbed the movie anyway and a third movie got past a limit of two).
        var reservation = limit is null ? null
            : _limits.Reserve(userId, limit, job.Request.Type, job.IsMovie ? 1 : episodes, shown.Size, DateTimeOffset.UtcNow);
        try
        {
            await SendGrab(job, g, shown, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (reservation is not null && !UserLimitService.MayHaveGrabbed(e))
        {
            _limits.Release(reservation);
            throw;
        }

        // The movie's Seerr request (made by the app) must wait until Radarr has it queued.
        var (queued, downloadId) = await WaitQueued(Arr(job), job, TimeSpan.FromSeconds(job.IsMovie ? 60 : 30), ct).ConfigureAwait(false);
        _notify.RememberGrab(downloadId, userId); // its "ready" goes to this user
        if (!job.IsMovie)
        {
            await RememberSeriesGrab(userId, job, downloadId, ct).ConfigureAwait(false);
        }

        return new { downloadId, title = shown.Title, queued };
    }

    /// <summary>For Seerr › Requests (series file no Seerr request). Never fails the grab.</summary>
    private async Task RememberSeriesGrab(Guid userId, SearchJob job, string? downloadId, CancellationToken ct)
    {
        try
        {
            var r = job.Request;
            var series = r.TvdbId is int tvdb
                ? (await Sonarr.Get($"/series?tvdbId={tvdb}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault()
                : null;
            var tvdbId = r.TvdbId ?? (int?)series?["tvdbId"] ?? 0;
            if (tvdbId <= 0)
            {
                return;
            }

            _seriesLog.Add(new SeriesGrab
            {
                UserId = userId.ToString("N"),
                TvdbId = tvdbId,
                TmdbId = r.TmdbId is > 0 ? r.TmdbId : (int?)series?["tmdbId"] is int t and > 0 ? t : null,
                Title = (string?)series?["title"] ?? string.Empty,
                Season = r.Season,
                Episode = r.Type == "episode" ? r.Episode : null,
                DownloadId = downloadId,
                At = DateTimeOffset.UtcNow,
            });
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Tortugarr: could not note the series download for Requests: {Error}", e.Message);
        }
    }

    /// <summary>
    /// Once per server, the first time an administrator opens the list: the series grabs of the
    /// last 90 days from Sonarr's history join it, as that administrator's.
    /// </summary>
    private async Task BackfillSeriesRequests(Guid admin, CancellationToken ct)
    {
        try
        {
            var records = new JsonArray();
            for (var page = 1; page <= 10; page++)
            {
                var res = await Sonarr.Get($"/history?eventType=1&page={page}&pageSize=250&sortKey=date&sortDirection=descending&includeSeries=true&includeEpisode=true", ct).ConfigureAwait(false);
                var batch = res?["records"] as JsonArray ?? new JsonArray();
                foreach (var r in batch.ToList())
                {
                    batch.Remove(r);
                    records.Add(r);
                }

                if (page * 250 >= ((int?)res?["totalRecords"] ?? 0))
                {
                    break;
                }
            }

            var now = DateTimeOffset.UtcNow;
            var added = _seriesLog.Backfill(SeriesRequestLog.FromSonarrHistory(records, admin.ToString("N"), now.AddDays(-90)), now);
            _log.LogInformation("Tortugarr: {Count} earlier series download(s) from Sonarr added to Requests", added);
        }
        catch (Exception e) when (e is UpstreamException or NotConfiguredException or HttpRequestException)
        {
            _log.LogWarning("Tortugarr: earlier series downloads not added to Requests yet: {Error}", e.Message);
        }
    }

    /// <summary>The series the app downloaded (the user's own, or everyone's for an administrator).</summary>
    public async Task<object> SeriesRequests(Guid? onlyUser, Func<string, string?> userName, CancellationToken ct, Guid? admin = null)
    {
        if (admin is Guid me && !_seriesLog.Backfilled)
        {
            await BackfillSeriesRequests(me, ct).ConfigureAwait(false);
        }

        var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var q = await Sonarr.Get("/queue?pageSize=500", ct).ConfigureAwait(false);
            foreach (var rec in q?["records"] as JsonArray ?? new JsonArray())
            {
                if ((string?)rec?["downloadId"] is { Length: > 0 } id)
                {
                    queued.Add(id);
                }
            }
        }
        catch (Exception e) when (e is UpstreamException or NotConfiguredException or HttpRequestException)
        {
            // Without Sonarr every row shows as done; the list itself still answers.
        }

        return new { items = SeriesRequestLog.Rows(_seriesLog.All(), onlyUser, queued, userName) };
    }

    private ArrClient Arr(SearchJob job) => job.IsMovie ? Radarr : Sonarr;

    /// <summary>
    /// A title whose folder's drive cannot hold the download moves, with its files, before the
    /// grab to the root to fill that has room for it (<see cref="FillFirst"/>), so the download can be imported. Sonarr always
    /// imports into the series' folder (2026-11-05: Detective Hole sat on E: with 67 MB left and
    /// every release said "may not fit"). Where files live does not matter to the app.
    /// </summary>
    private async Task MakeRoomAsync(ArrClient arr, SearchJob job, long size, CancellationToken ct)
    {
        var id = job.ArrId;
        if (job.Request.Type == "episode")
        {
            id = (int?)(await arr.Get($"/episode/{job.ArrId}", ct).ConfigureAwait(false))?["seriesId"] ?? 0;
        }

        var path = job.IsMovie ? $"/movie/{id}" : $"/series/{id}";
        var title = id > 0 ? await arr.Get(path, ct).ConfigureAwait(false) : null;
        var from = ((string?)title?["rootFolderPath"] ?? string.Empty).TrimEnd('/');
        if (title is null || from.Length == 0)
        {
            return;
        }

        var roots = await arr.Get("/rootfolder", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        var free = (long?)roots.FirstOrDefault(r => ((string?)r?["path"] ?? string.Empty).TrimEnd('/') == from)?["freeSpace"];
        if (free is long f && IncomingForTitle(Cfg.IncomingRoots, (string?)title["path"] ?? from) is { } inc)
        {
            free = f - await PendingOnDriveAsync(inc.Remote, ct).ConfigureAwait(false);
        }

        if (!NeedsRoom(free, size))
        {
            return;
        }

        var target = (await RootToFill(arr, ct, job.IsMovie && IsDocumentary(title), size).ConfigureAwait(false)).TrimEnd('/');
        if (target == from)
        {
            return;
        }

        await arr.Put(job.IsMovie ? "/movie/editor" : "/series/editor", new JsonObject
        {
            [job.IsMovie ? "movieIds" : "seriesIds"] = new JsonArray(id),
            ["rootFolderPath"] = target,
            ["moveFiles"] = true,
        }, ct).ConfigureAwait(false);
        _log.LogWarning("Tortugarr: {Title} moved from {From} to {To} before the grab: no room for {Size} MB", (string?)title["title"], from, target, size >> 20);
    }

    /// <summary>
    /// Bytes still to come on the drive of a client path (H:\-=Serier=-\.incoming -> every
    /// unfinished torrent on H:). qBittorrent does not reserve space, so free space alone said yes
    /// to every grab of a night's batch (2026-11-30: 109 GB sent to a nearly full H:).
    /// </summary>
    internal static long PendingOnDrive(IEnumerable<JsonNode?> torrents, string remote)
    {
        var drive = remote.Length >= 2 && remote[1] == ':' ? remote[..2] : null;
        return torrents
            .Select(DownloadPlacement.From).OfType<DownloadPlacement.Torrent>()
            .Where(t => drive is not null
                ? t.SavePath.StartsWith(drive, StringComparison.OrdinalIgnoreCase)
                : DownloadPlacement.RootOf(t.SavePath, new[] { remote }) is not null)
            .Sum(t => Math.Max(0, t.Left));
    }

    private async Task<long> PendingOnDriveAsync(string remote, CancellationToken ct)
    {
        try
        {
            return PendingOnDrive(await Qbit.ListAll(ct).ConfigureAwait(false), remote);
        }
        catch (Exception e) when (e is UpstreamException or HttpRequestException)
        {
            return 0;
        }
    }

    /// <summary>True when a drive with this much free space cannot take the download (2 GB to spare).</summary>
    internal static bool NeedsRoom(long? free, long size) => free is long f && f < size + (2L << 30);

    /// <summary>Asks Radarr/Sonarr to download the release the user picked.</summary>
    private async Task SendGrab(SearchJob job, GrabRequest g, ReleaseDto shown, CancellationToken ct)
    {
        var arr = Arr(job);
        if (job.IsMovie && await ProfileForTier(arr, shown.Title, ct).ConfigureAwait(false) is int profile)
        {
            var movie = await arr.Get($"/movie/{job.ArrId}", ct).ConfigureAwait(false);
            if (movie is JsonObject m && (int?)m["qualityProfileId"] is int current && current != profile
                && !ProfileAllows(await arr.Get($"/qualityprofile/{current}", ct).ConfigureAwait(false), shown.Quality))
            {
                // Only when the movie's profile does not take this quality: a wide profile stays.
                m["qualityProfileId"] = profile;
                await arr.Put($"/movie/{job.ArrId}", m, ct).ConfigureAwait(false);
            }
        }

        await PointCategoryAtDriveToFill(job.IsMovie ? Cfg.MovieCategory : Cfg.TvCategory, shown.Size, ct).ConfigureAwait(false);
        await MakeRoomAsync(arr, job, shown.Size, ct).ConfigureAwait(false);
        await PointCategoryAtTitleLibrary(arr, job, shown.Size, ct).ConfigureAwait(false);
        try
        {
            if (shown.ViaOriginalTitle)
            {
                await PushGrab(arr, job, shown, ct).ConfigureAwait(false);
            }
            else
            {
                await arr.Post("/release", GrabBody(job.Request.Type, job.ArrId, g.Guid, g.IndexerId), ct, 60).ConfigureAwait(false);
            }
        }
        catch (UpstreamException e) when (e.Message.Contains("in cache", StringComparison.OrdinalIgnoreCase))
        {
            // Only "not in the release cache" means the search is too old; any other 404 is reported
            // as it is (a grab of an SD release once came back as "search expired": Radarr had
            // answered "Unable to find matching movie").
            throw new SearchExpiredException();
        }
        catch (UpstreamException) when (Cfg.DownloadClientType == "qbittorrent")
        {
            // The *arr only says "Failed to connect to qBittorrent" when qBittorrent refused a
            // torrent it already has (HTTP 409). Say what is really going on; never delete it.
            JsonNode? hit = null;
            try
            {
                hit = FindTorrent(await Qbit.ListAll(ct).ConfigureAwait(false), shown.InfoHash, shown.Title);
            }
            catch (Exception e) when (e is UpstreamException or NotConfiguredException)
            {
                _log.LogWarning("Tortugarr: could not look in qBittorrent after a failed grab: {Message}", e.Message);
            }

            if (hit is not null)
            {
                throw new AlreadyInClientException(((string?)hit["hash"] ?? string.Empty).ToUpperInvariant(),
                    (string?)hit["category"] ?? string.Empty, Math.Round((double?)hit["progress"] ?? 0, 3), (string?)hit["state"] ?? string.Empty);
            }

            throw;
        }
    }

    /// <summary>
    /// The body of the *arr's POST /release. The search was made for this title, so its id goes along:
    /// Radarr/Sonarr use it only when they could not match the release themselves (often for SD or
    /// oddly named releases) and otherwise answer 404 "Unable to find matching movie/series".
    /// </summary>
    internal static Dictionary<string, object> GrabBody(string type, int arrId, string guid, int indexerId)
    {
        var body = new Dictionary<string, object> { ["guid"] = guid, ["indexerId"] = indexerId };
        var key = type switch { "movie" => "movieId", "episode" => "episodeId", _ => "seriesId" };
        body[key] = arrId;
        return body;
    }

    /// <summary>The torrent for a release: by info hash when known, else by name (file extension ignored).</summary>
    internal static JsonNode? FindTorrent(JsonArray torrents, string infoHash, string title)
    {
        static string Norm(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", string.Empty);

        // A single-file torrent is named after its file; only a video extension is dropped.
        static string Name(string s) => Norm(Regex.Replace(s.Trim(), @"\.(mkv|mp4|m4v|avi|mov|ts|wmv|webm|mpg|mpeg)$", string.Empty, RegexOptions.IgnoreCase));

        var list = torrents.Where(t => t is not null).Select(t => t!).ToList();
        if (!string.IsNullOrWhiteSpace(infoHash))
        {
            var byHash = list.FirstOrDefault(t => string.Equals((string?)t["hash"], infoHash, StringComparison.OrdinalIgnoreCase));
            if (byHash is not null)
            {
                return byHash;
            }
        }

        var want = Norm(title);
        return want.Length == 0 ? null : list.FirstOrDefault(t => Name((string?)t["name"] ?? string.Empty) == want);
    }

    /// <summary>
    /// True once Radarr/Sonarr has the grab in its queue (or already imported it). The app makes
    /// the Seerr request only then: that request makes the *arr search, and its search only sees
    /// downloads in its queue. The queue is rebuilt from the download client about once a minute,
    /// so a "grabbed" history entry alone is too early - on 2026-10-20 a Seerr request seven
    /// seconds after the grab got a second copy of the same movie. Asking for
    /// RefreshMonitoredDownloads puts the grab in the queue within seconds.
    /// </summary>
    private static async Task<(bool, string?)> WaitQueued(ArrClient arr, SearchJob job, TimeSpan wait, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow.AddSeconds(-5);
        var end = DateTimeOffset.UtcNow + wait;
        string? downloadId = null;
        var refreshed = DateTimeOffset.MinValue;
        while (DateTimeOffset.UtcNow < end)
        {
            // No eventType in the query: Sonarr 4 only takes it as a number there (HTTP 400 for
            // "grabbed"), while every answer names it as text - so it is filtered here.
            var hist = await arr.Get(job.IsMovie ? $"/history/movie?movieId={job.ArrId}"
                : job.Request.Type == "episode" ? $"/history?episodeId={job.ArrId}&pageSize=50&sortKey=date&sortDirection=descending"
                : $"/history/series?seriesId={job.ArrId}", ct).ConfigureAwait(false);
            var recent = (hist as JsonArray ?? hist?["records"] as JsonArray ?? new JsonArray())
                .Where(h => DateTimeOffset.TryParse((string?)h?["date"], out var d) && d >= since)
                .ToList();
            downloadId ??= recent
                .Where(h => string.Equals((string?)h?["eventType"], "grabbed", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(h => (string?)h?["date"])
                .Select(h => (string?)h?["downloadId"])
                .FirstOrDefault();

            // A fast download can be imported - and gone from the queue - before we look.
            if (downloadId is not null && recent.Any(h =>
                    string.Equals((string?)h?["downloadId"], downloadId, StringComparison.OrdinalIgnoreCase)
                    && ((string?)h?["eventType"] ?? string.Empty).Contains("Imported", StringComparison.OrdinalIgnoreCase)))
            {
                return (true, downloadId);
            }

            var q = await arr.Get("/queue?pageSize=200", ct).ConfigureAwait(false);
            if (q?["records"] is JsonArray recs)
            {
                var hit = recs.FirstOrDefault(r => job.IsMovie
                    ? (int?)r?["movieId"] == job.ArrId
                    : job.Request.Type == "episode" ? (int?)r?["episodeId"] == job.ArrId : (int?)r?["seriesId"] == job.ArrId);
                if (hit is not null)
                {
                    return (true, (string?)hit["downloadId"]);
                }
            }

            // Grabbed but not in the queue yet: have the *arr read the download client now
            // instead of at its next minute.
            if (downloadId is not null && DateTimeOffset.UtcNow - refreshed > TimeSpan.FromSeconds(10))
            {
                refreshed = DateTimeOffset.UtcNow;
                try
                {
                    await arr.Post("/command", new JsonObject { ["name"] = "RefreshMonitoredDownloads" }, ct).ConfigureAwait(false);
                }
                catch (UpstreamException)
                {
                    // The minute refresh still comes.
                }
            }

            await Task.Delay(2000, ct).ConfigureAwait(false);
        }

        // Not in the queue in time: report it as not queued, so the app leaves Seerr alone
        // rather than risk a second download.
        return (false, downloadId);
    }

    // ------------------------------------------------------------------ downloads (3.4 - 3.6)

    public async Task<object> Downloads(CancellationToken ct)
    {
        var items = new List<object>();
        var live = await LiveTorrents(ct).ConfigureAwait(false);
        foreach (var (arr, kind) in new[] { (Radarr, "movie"), (Sonarr, "episode") })
        {
            var q = await arr.Get(kind == "movie" ? "/queue?pageSize=200&includeMovie=true" : "/queue?pageSize=200&includeSeries=true&includeEpisode=true", ct).ConfigureAwait(false);
            var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in q?["records"] as JsonArray ?? new JsonArray())
            {
                if (r is null)
                {
                    continue;
                }

                queued.Add((string?)r["downloadId"] ?? string.Empty);

                var size = (double?)r["size"] ?? 0;
                var left = (double?)r["sizeleft"] ?? 0;
                // Radarr/Sonarr ask the client once a minute; qBittorrent knows it now.
                if (live.TryGetValue((string?)r["downloadId"] ?? string.Empty, out var now))
                {
                    (size, left) = (now.Size > 0 ? now.Size : size, now.Left);
                }

                items.Add(new
                {
                    downloadId = (string?)r["downloadId"],
                    kind,
                    title = (string?)r["title"],
                    name = kind == "movie" ? (string?)r["movie"]?["title"] : (string?)r["series"]?["title"],
                    tmdbId = kind == "movie" ? (int?)r["movie"]?["tmdbId"] : null,
                    tvdbId = kind == "episode" ? (int?)r["series"]?["tvdbId"] : null,
                    season = kind == "episode" ? (int?)r["episode"]?["seasonNumber"] : null,
                    episode = kind == "episode" ? (int?)r["episode"]?["episodeNumber"] : null,
                    status = Status(r),
                    progress = size > 0 ? Math.Round((size - left) / size, 3) : 0,
                    size = (long)size,
                    sizeLeft = (long)left,
                    etaSeconds = TimeSpan.TryParse((string?)r["timeleft"], out var t) ? (long)t.TotalSeconds : (long?)null,
                    messages = (r["statusMessages"] as JsonArray ?? new JsonArray())
                        .SelectMany(m => (m?["messages"] as JsonArray ?? new JsonArray()).Select(x => (string?)x))
                        .Where(x => !string.IsNullOrEmpty(x)).ToList(),
                });
            }

            items.AddRange(await EarlyGrabItems(arr, kind, queued, live, ct).ConfigureAwait(false));
        }

        items.AddRange(await AdultDownloads(ct).ConfigureAwait(false));
        return new { items };
    }

    /// <summary>
    /// Grabs Radarr/Sonarr have not put in their queue yet. They read the download client once a
    /// minute, so a new download had no bar for up to a minute (2026-10-21, Clean Hands). Their
    /// history has the grab at once; qBittorrent has its progress.
    /// </summary>
    private async Task<List<object>> EarlyGrabItems(ArrClient arr, string kind, HashSet<string> queued, Dictionary<string, (double Size, double Left)> live, CancellationToken ct)
    {
        var items = new List<object>();
        if (live.Count == 0)
        {
            return items;
        }

        try
        {
            var path = kind == "movie"
                ? "/history?pageSize=50&sortKey=date&sortDirection=descending&includeMovie=true"
                : "/history?pageSize=50&sortKey=date&sortDirection=descending&includeSeries=true&includeEpisode=true";
            var history = (await arr.Get(path, ct).ConfigureAwait(false))?["records"] as JsonArray ?? new JsonArray();
            foreach (var g in EarlyGrabs(history, queued, DateTimeOffset.UtcNow))
            {
                var id = (string?)g["downloadId"] ?? string.Empty;
                if (!live.TryGetValue(id, out var now))
                {
                    continue; // not in qBittorrent (yet): nothing to show a bar for
                }

                items.Add(new
                {
                    downloadId = id.ToUpperInvariant(),
                    kind,
                    title = (string?)g["sourceTitle"],
                    name = kind == "movie" ? (string?)g["movie"]?["title"] : (string?)g["series"]?["title"],
                    tmdbId = kind == "movie" ? (int?)g["movie"]?["tmdbId"] : null,
                    tvdbId = kind == "episode" ? (int?)g["series"]?["tvdbId"] : null,
                    season = kind == "episode" ? (int?)g["episode"]?["seasonNumber"] : null,
                    episode = kind == "episode" ? (int?)g["episode"]?["episodeNumber"] : null,
                    status = "downloading",
                    progress = now.Size > 0 ? Math.Round((now.Size - now.Left) / now.Size, 3) : 0,
                    size = (long)now.Size,
                    sizeLeft = (long)now.Left,
                    etaSeconds = (long?)null,
                    messages = new List<string>(),
                });
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "Tortugarr: {Arr} history unavailable for new grabs", arr.Name);
        }

        return items;
    }

    /// <summary>Grabs of the last 10 minutes that are not queued, imported or failed yet, one per
    /// download (a season pack is one grab per episode). Newest first, as the history is.</summary>
    internal static List<JsonNode> EarlyGrabs(JsonArray history, HashSet<string> queued, DateTimeOffset now)
    {
        var done = history
            .Where(h => (string?)h?["eventType"] is not null and not "grabbed")
            .Select(h => (string?)h!["downloadId"] ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return history
            .Where(h => h is not null && (string?)h["eventType"] == "grabbed")
            .Where(h => DateTimeOffset.TryParse((string?)h!["date"], out var at) && now - at < TimeSpan.FromMinutes(10))
            .Where(h => (string?)h!["downloadId"] is { Length: > 0 } id && !queued.Contains(id) && !done.Contains(id) && seen.Add(id))
            .Select(h => h!)
            .ToList();
    }

    /// <summary>Size and bytes left per torrent hash from qBittorrent; empty for another client
    /// or when qBittorrent does not answer (the Radarr/Sonarr figures are used then).</summary>
    private async Task<Dictionary<string, (double Size, double Left)>> LiveTorrents(CancellationToken ct)
    {
        var live = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        if (!HasTorrentClient(Cfg))
        {
            return live;
        }

        try
        {
            var qbit = Qbit;
            var torrents = (await qbit.List(Cfg.MovieCategory, ct).ConfigureAwait(false))
                .Concat(await qbit.List(Cfg.TvCategory, ct).ConfigureAwait(false));
            foreach (var t in torrents)
            {
                if ((string?)t?["hash"] is { } hash)
                {
                    live[hash] = ((double?)t["size"] ?? 0, (double?)t["amount_left"] ?? 0);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "Tortugarr: live qBittorrent progress unavailable");
        }

        return live;
    }

    private static string Status(JsonNode r)
    {
        var tracked = ((string?)r["trackedDownloadState"] ?? string.Empty).ToLowerInvariant();
        var status = ((string?)r["status"] ?? string.Empty).ToLowerInvariant();
        return tracked switch
        {
            "importpending" => "importPending",
            "importing" => "importing",
            "imported" => "completed",
            "failedpending" or "failed" => "failed",
            _ => status switch
            {
                "queued" or "delay" => "queued",
                "paused" => "paused",
                "completed" => "completed",
                "failed" => "failed",
                "warning" => "warning",
                _ => "downloading",
            },
        };
    }

    /// <summary>The *arr and queue record that hold a download id.</summary>
    private async Task<(ArrClient Arr, JsonNode Record)> FindQueued(string downloadId, CancellationToken ct)
    {
        foreach (var arr in new[] { Radarr, Sonarr })
        {
            var q = await arr.Get("/queue?pageSize=200", ct).ConfigureAwait(false);
            var hit = (q?["records"] as JsonArray)?.FirstOrDefault(r => string.Equals((string?)r?["downloadId"], downloadId, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                return (arr, hit);
            }
        }

        throw new KeyNotFoundException("download not found");
    }

    public async Task Remove(string downloadId, bool blocklist, CancellationToken ct)
    {
        if (await IsAdultDownload(downloadId, ct).ConfigureAwait(false))
        {
            await Qbit.Delete(downloadId, deleteFiles: true, ct).ConfigureAwait(false); // no *arr, so no blocklist
            return;
        }

        var (arr, rec) = await FindQueued(downloadId, ct).ConfigureAwait(false);
        await arr.Delete($"/queue/{(int)rec["id"]!}?removeFromClient=true&blocklist={(blocklist ? "true" : "false")}&skipRedownload=false", ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ fake downloads

    /// <summary>
    /// Why Radarr/Sonarr refuse to import a finished download that holds no video: an .exe
    /// (qBittorrent skips those, so nothing is left), a .zip, a sample only. Seen 2026-11-07:
    /// Sonarr grabbed "Nocturne S01E03 … MeGusta" by itself, the torrent was an .exe, and it
    /// sat at 100 % in qBittorrent forever.
    /// </summary>
    internal static readonly System.Text.RegularExpressions.Regex FakeImportReason = new(
        @"no files found are eligible for import|unsupported extension|potentially dangerous|dangerous file|executable file|not a video file|no video files? found",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Reasons that say the *arr could not reach the files, not that they hold no video
    /// (2026-11-13: after a Windows restart drive I: was not mounted in the server, Radarr saw an
    /// empty folder, and two complete 4K films were deleted as "fake"). Never a reason to delete.
    /// </summary>
    internal static readonly System.Text.RegularExpressions.Regex PathProblemReason = new(
        @"path does not exist|not accessible|access to the path|permission denied|no such file or directory|could not find (a part of )?the path|unable to access|is not a valid path",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>File types that make a download real, whatever the *arr says about it.</summary>
    internal static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".ts", ".m2ts", ".mts", ".wmv", ".webm", ".mpg", ".mpeg", ".iso",
    };

    /// <summary>Smallest file that counts as video when deciding a download is not fake (samples are smaller).</summary>
    internal const long RealVideoBytes = 150L * 1024 * 1024;

    /// <summary>True when a torrent's file list holds a real video file.</summary>
    internal static bool HoldsVideo(IEnumerable<(string Name, long Size)> files) =>
        files.Any(f => f.Size >= RealVideoBytes && VideoExtensions.Contains(System.IO.Path.GetExtension(f.Name)));

    /// <summary>Finished downloads one *arr will never import because they hold no video.</summary>
    internal static List<FakeDownload> FindFakes(string arrName, JsonArray? records)
    {
        var found = new List<FakeDownload>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records ?? new JsonArray())
        {
            if (r is null)
            {
                continue;
            }

            var tracked = ((string?)r["trackedDownloadState"] ?? string.Empty).ToLowerInvariant();
            if (tracked is not ("importpending" or "importblocked"))
            {
                continue;
            }

            var done = string.Equals((string?)r["status"], "completed", StringComparison.OrdinalIgnoreCase)
                || (double.TryParse(r["sizeleft"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var left) && left == 0);
            var downloadId = (string?)r["downloadId"];
            if (!done || string.IsNullOrEmpty(downloadId) || r["id"] is null)
            {
                continue;
            }

            var why = string.Join("; ", (r["statusMessages"] as JsonArray ?? new JsonArray())
                .SelectMany(m => (m?["messages"] as JsonArray ?? new JsonArray()).Select(x => (string?)x))
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            var match = FakeImportReason.Match(why);
            if (!match.Success || PathProblemReason.IsMatch(why) || !ids.Add(downloadId))
            {
                continue; // a season pack has one record per episode; the download is one
            }

            found.Add(new FakeDownload(arrName, (int)r["id"]!, downloadId, (string?)r["title"] ?? downloadId, why));
        }

        return found;
    }

    /// <summary>All fake downloads Radarr and Sonarr hold right now.</summary>
    internal async Task<List<FakeDownload>> ListFakes(CancellationToken ct)
    {
        var all = new List<FakeDownload>();
        foreach (var name in new[] { "Radarr", "Sonarr" })
        {
            try
            {
                var arr = name == "Radarr" ? Radarr : Sonarr; // throws when not set up
                var q = await arr.Get("/queue?pageSize=1000", ct).ConfigureAwait(false);
                all.AddRange(FindFakes(name, q?["records"] as JsonArray));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogDebug(e, "Tortugarr: queue unavailable for the fake-download check");
            }
        }

        return all;
    }

    /// <summary>Removes a fake from qBittorrent with its files, blocklists it and lets the *arr search again.</summary>
    /// <summary>
    /// Asks the torrent client what the download really holds. Null when that cannot be told
    /// (client unreachable, metadata missing): the caller must then leave the download alone.
    /// </summary>
    internal async Task<bool?> DownloadHoldsVideo(FakeDownload fake, CancellationToken ct)
    {
        try
        {
            var files = await Qbit.Files(fake.DownloadId, ct).ConfigureAwait(false);
            return files is null ? null : HoldsVideo(files);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    internal async Task RemoveFake(FakeDownload fake, CancellationToken ct)
    {
        var arr = fake.Arr == "Radarr" ? Radarr : Sonarr;
        await arr.Delete($"/queue/{fake.QueueId}?removeFromClient=true&blocklist=true&skipRedownload=false", ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ early grabs

    /// <summary>A release posted before the film can exist in that quality (the search rule 4.1, for any grab).</summary>
    internal static bool IsEarlyGrab(DateTimeOffset? published, DateTimeOffset? homeRelease, int earlyDays) =>
        published is not null && homeRelease is not null && published.Value < homeRelease.Value.AddDays(-earlyDays);

    /// <summary>
    /// Radarr downloads whose release was posted well before the film came out at home (2026-11-08):
    /// once Nolan's "The Odyssey" is out digitally, Radarr's own RSS would happily grab a mockbuster
    /// "The Odyssey (2026) 1080p" posted months earlier. The app's searches already drop these; this
    /// covers what Radarr grabs by itself. Each download id is looked at once (<paramref name="seen"/>).
    /// </summary>
    internal async Task<List<EarlyGrab>> ListEarlyGrabs(HashSet<string> seen, CancellationToken ct)
    {
        var found = new List<EarlyGrab>();
        var q = await Radarr.Get("/queue?pageSize=1000&includeMovie=true", ct).ConfigureAwait(false);
        var records = (q?["records"] as JsonArray ?? new JsonArray()).Where(r => r is not null).Select(r => r!).ToList();
        var present = records.Select(r => (string?)r["downloadId"]).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        seen.RemoveWhere(id => !present.Contains(id));
        foreach (var r in records)
        {
            var id = (string?)r["downloadId"];
            if (string.IsNullOrEmpty(id) || r["id"] is null || !seen.Add(id) || r["movie"] is not { } movie)
            {
                continue;
            }

            var home = HomeRelease(movie);
            if (home is null)
            {
                continue;
            }

            var hist = await Radarr.Get($"/history?downloadId={Uri.EscapeDataString(id)}&pageSize=20", ct).ConfigureAwait(false);
            var grabbed = (hist?["records"] as JsonArray ?? new JsonArray())
                .FirstOrDefault(h => string.Equals((string?)h?["eventType"], "grabbed", StringComparison.OrdinalIgnoreCase));
            var published = DateTimeOffset.TryParse((string?)grabbed?["data"]?["publishedDate"], out var p) ? p : (DateTimeOffset?)null;
            if (IsEarlyGrab(published, home, Cfg.EarlyReleaseDays))
            {
                found.Add(new EarlyGrab((int)r["id"]!, id, (string?)r["title"] ?? id, (string?)movie["title"] ?? string.Empty, published!.Value, home.Value));
            }
        }

        return found;
    }

    /// <summary>Removes an early grab with its files and blocklists it; no new search (RSS keeps watching).</summary>
    internal Task RejectEarlyGrab(EarlyGrab g, CancellationToken ct) =>
        Radarr.Delete($"/queue/{g.QueueId}?removeFromClient=true&blocklist=true&skipRedownload=true", ct);

    // ------------------------------------------------------------------ stalled downloads

    /// <summary>How far a replacement may be from the stalled release's size.</summary>
    internal const long ReplacementSizeSlack = 2L << 30;

    /// <summary>
    /// Ends a download that got no data for hours. Radarr/Sonarr ones leave the queue (removed
    /// from qBittorrent with their files, release blocklisted) and get the best-seeded release
    /// within 2 GB of the old size; with none, Radarr/Sonarr search on their own. XXX downloads
    /// are deleted with their files. Anything else is only stopped. Returns what happened, for
    /// the admin.
    /// </summary>
    internal async Task<string> GiveUpStalled(StalledDownload dead, CancellationToken ct)
    {
        var c = Cfg;
        if (await IsAdultDownload(dead.Hash, ct).ConfigureAwait(false))
        {
            await Qbit.Delete(dead.Hash, deleteFiles: true, ct).ConfigureAwait(false);
            return "It was removed from qBittorrent together with its partial files.";
        }

        var isMovie = dead.Category == c.MovieCategory;
        var isTv = dead.Category == c.TvCategory;
        if (isMovie || isTv)
        {
            var arr = isMovie ? Radarr : Sonarr;
            var q = await arr.Get(isMovie ? "/queue?pageSize=1000" : "/queue?pageSize=1000&includeUnknownSeriesItems=false", ct).ConfigureAwait(false);
            var records = (q?["records"] as JsonArray ?? new JsonArray())
                .Where(r => string.Equals((string?)r?["downloadId"], dead.Hash, StringComparison.OrdinalIgnoreCase))
                .Select(r => r!).ToList();
            if (records.Count > 0)
            {
                // A magnet without metadata has no size in qBittorrent; the queue knows the release's.
                var size = dead.Size > 0 ? (long)dead.Size : (long?)records[0]["size"] ?? 0;
                return await ReplaceStalled(arr, isMovie, records, size, ct).ConfigureAwait(false);
            }
        }

        await Qbit.Stop(new[] { dead.Hash }, ct).ConfigureAwait(false);
        return "Radarr/Sonarr do not know it, so Tortugarr only stopped it; remove it in qBittorrent if you do not want it.";
    }

    private async Task<string> ReplaceStalled(ArrClient arr, bool isMovie, List<JsonNode> records, long size, CancellationToken ct)
    {
        var first = records[0];
        string type;
        int arrId;
        string releasePath;
        object fallback;
        DateTimeOffset? home = null;
        if (isMovie)
        {
            type = "movie";
            arrId = (int)first["movieId"]!;
            releasePath = $"/release?movieId={arrId}";
            fallback = new { name = "MoviesSearch", movieIds = new[] { arrId } };
            if (await arr.Get($"/movie/{arrId}", ct).ConfigureAwait(false) is { } movie)
            {
                home = HomeRelease(movie);
            }
        }
        else
        {
            var episodes = records.Select(r => (int?)r["episodeId"]).Where(i => i is not null).Select(i => i!.Value).Distinct().ToArray();
            var seriesId = (int)first["seriesId"]!;
            var season = (int?)first["seasonNumber"] ?? 0;
            if (episodes.Length > 1)
            {
                type = "season";
                arrId = seriesId;
                releasePath = $"/release?seriesId={seriesId}&seasonNumber={season}";
                fallback = new { name = "SeasonSearch", seriesId, seasonNumber = season };
            }
            else
            {
                type = "episode";
                arrId = episodes.FirstOrDefault();
                releasePath = $"/release?episodeId={arrId}";
                fallback = new { name = "EpisodeSearch", episodeIds = episodes };
            }
        }

        // Out of the queue and qBittorrent, release blocklisted; no automatic redownload, the
        // replacement is picked here.
        await arr.Delete($"/queue/{(int)first["id"]!}?removeFromClient=true&blocklist=true&skipRedownload=true", ct).ConfigureAwait(false);

        var raw = await arr.Get(releasePath, ct, 120).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        var (releases, _) = new ReleaseFilter(Cfg).Apply(raw.Where(x => x is not null).Select(x => ArrRelease.FromJson(x!)), type, home);
        await CheckLiveSeeds(releases, ct).ConfigureAwait(false);
        var pick = PickReplacement(releases, size, wantPack: type == "season");
        var app = isMovie ? "Radarr" : "Sonarr";
        if (pick is null)
        {
            await arr.Post("/command", fallback, ct).ConfigureAwait(false);
            return $"It was removed with its partial files and blocklisted. No release within 2 GB of its size had seeders, so {app} is searching for another one itself.";
        }

        await arr.Post("/release", GrabBody(type, arrId, pick.Guid, pick.IndexerId), ct, 60).ConfigureAwait(false);
        var seeds = pick.LiveSeeders ?? pick.Seeders;
        _log.LogInformation("Tortugarr replaced a stalled download with {Title} ({Seeders} seeders, {Size} bytes)", pick.Title, seeds, pick.Size);
        return $"It was removed with its partial files and blocklisted, and {app} now downloads {pick.Title} instead ({seeds} seeders, {pick.Size / (double)(1L << 30):0.0} GB).";
    }

    /// <summary>
    /// The replacement for a stalled release: torrents with seeders, within 2 GB of the old size,
    /// most seeders first (468 seeders at 2.6 GB beat 2 at 2.2 GB); the closer size breaks a tie.
    /// Blocklisted and wrong-title releases never get here (ReleaseFilter drops them).
    /// </summary>
    internal static ReleaseDto? PickReplacement(IEnumerable<ReleaseDto> releases, long size, bool wantPack = false) =>
        releases
            .Where(r => r.SeasonPack == wantPack) // a pack for a pack, one episode for one
            .Where(r => !r.Dead && (r.LiveSeeders ?? r.Seeders ?? 0) > 0)
            .Where(r => !string.Equals(r.Protocol, "usenet", StringComparison.OrdinalIgnoreCase))
            .Where(r => size <= 0 || Math.Abs(r.Size - size) <= ReplacementSizeSlack)
            .OrderByDescending(r => r.LiveSeeders ?? r.Seeders ?? 0) // the trackers' number beats the indexer's
            .ThenBy(r => Math.Abs(r.Size - size))
            .FirstOrDefault();

    public async Task<object> Check(string downloadId, CancellationToken ct)
    {
        var c = Cfg;
        if (!HasTorrentClient(c))
        {
            throw new NotConfiguredException("the video check (needs a torrent client)");
        }

        // qBittorrent itself, not the Radarr/Sonarr queue: a grab is not in the queue at once, and a
        // fast download is imported and gone from it before the app asks (lab: 404 for 79 s).
        var qbit = Qbit;
        var torrent = (await qbit.ListAll(ct).ConfigureAwait(false))
            .FirstOrDefault(t => string.Equals((string?)t?["hash"], downloadId, StringComparison.OrdinalIgnoreCase));
        var category = (string?)torrent?["category"];
        if (torrent is null || (category != c.MovieCategory && category != c.TvCategory && category != c.AdultCategory))
        {
            throw new KeyNotFoundException("download not found in qBittorrent");
        }

        var (hasVideo, files) = await ScreenDownload(qbit, downloadId, category!, ct).ConfigureAwait(false);
        if (hasVideo is null)
        {
            return new { hasVideo = (bool?)null, files = Array.Empty<object>(), action = "wait" };
        }

        return new { hasVideo, files = files!.Select(f => new { name = f.Name, size = f.Size }), action = hasVideo == true ? "kept" : "removed" };
    }

    /// <summary>
    /// The video check itself: null while a magnet has no file list yet, true when a video is in
    /// it, false when there is none - then the download is removed and blocklisted. The app asks
    /// for it after its own grabs; the watchdog runs it on every new torrent (2026-11-07: Sonarr's
    /// own RSS grabs of an .exe and a .zip never passed it and sat in qBittorrent for hours).
    /// </summary>
    internal async Task<(bool? HasVideo, List<(string Name, long Size)>? Files)> ScreenDownload(ITorrentClient qbit, string hash, string category, CancellationToken ct)
    {
        var files = await qbit.Files(hash, ct).ConfigureAwait(false);
        if (files is null)
        {
            return (null, null);
        }

        var filter = new ReleaseFilter(Cfg);
        var hasVideo = files.Any(f => filter.IsVideo(f.Name, f.Size));
        if (!hasVideo)
        {
            await RemoveWithoutVideo(hash, category, ct).ConfigureAwait(false);
        }

        return (hasVideo, files);
    }

    /// <summary>
    /// The categories the watchdog screens: Radarr's and Sonarr's. XXX downloads always come
    /// from the app, which checks them itself, and short clips may be under the video minimum.
    /// </summary>
    internal bool IsScreenedCategory(string? category)
    {
        var c = Cfg;
        return !string.IsNullOrEmpty(category) && (category == c.MovieCategory || category == c.TvCategory);
    }

    /// <summary>
    /// A download without a video: removed and its release blocklisted - through the queue when
    /// Radarr/Sonarr list it, otherwise by marking its grab failed in their history (which
    /// blocklists it too) and removing the torrent with its files.
    /// </summary>
    private async Task RemoveWithoutVideo(string downloadId, string category, CancellationToken ct)
    {
        var c = Cfg;
        if (category == c.AdultCategory)
        {
            await Qbit.Delete(downloadId, deleteFiles: true, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await Remove(downloadId, blocklist: true, ct).ConfigureAwait(false);
            return;
        }
        catch (KeyNotFoundException)
        {
            // not in the queue (yet or any more)
        }

        var arr = category == c.MovieCategory ? Radarr : Sonarr;
        var hist = await arr.Get($"/history?downloadId={Uri.EscapeDataString(downloadId)}&pageSize=50", ct).ConfigureAwait(false);
        var grabbed = (hist?["records"] as JsonArray ?? new JsonArray())
            .FirstOrDefault(h => string.Equals((string?)h?["eventType"], "grabbed", StringComparison.OrdinalIgnoreCase));
        if (grabbed is not null)
        {
            await arr.Post($"/history/failed/{(int)grabbed["id"]!}", new JsonObject(), ct).ConfigureAwait(false);
        }

        await Qbit.Delete(downloadId, deleteFiles: true, ct).ConfigureAwait(false);
    }

    public async Task<object> Space(CancellationToken ct)
    {
        var c = Cfg;
        if (HasTorrentClient(c))
        {
            var qbit = Qbit;
            var free = await qbit.FreeSpace(ct).ConfigureAwait(false);
            if (free is not null)
            {
                return new { path = "/data/torrents", freeBytes = free.Value, totalBytes = (long?)null };
            }
        }

        // Other clients: Radarr's view of the disk that holds /data.
        var disks = await Radarr.Get("/diskspace", ct).ConfigureAwait(false) as JsonArray ?? new JsonArray();
        var d = disks.Where(x => "/data".StartsWith(((string?)x?["path"] ?? "\u0000").TrimEnd('/') + "/", StringComparison.Ordinal) || (string?)x?["path"] == "/data")
            .OrderByDescending(x => ((string?)x?["path"])?.Length ?? 0).FirstOrDefault() ?? disks.FirstOrDefault();
        return new { path = (string?)d?["path"] ?? "/data", freeBytes = (long?)d?["freeSpace"] ?? 0, totalBytes = (long?)d?["totalSpace"] };
    }

    // ------------------------------------------------------------------ subtitles (3.8)

    internal BazarrClient Bazarr => new(Http, Cfg.BazarrUrl, Cfg.BazarrApiKey);

    /// <summary>Bazarr knows movies by Radarr id and episodes by Sonarr episode id.</summary>
    private async Task<(string Kind, int MovieId, int SeriesId, int EpisodeId)> BazarrIds(string type, int? tmdbId, int? tvdbId, int? season, int? episode, CancellationToken ct)
    {
        if (type == "movie" && tmdbId > 0)
        {
            var m = (await Radarr.Get($"/movie?tmdbId={tmdbId}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault()
                    ?? throw new KeyNotFoundException("the movie is not in Radarr");
            return ("movie", (int)m["id"]!, 0, 0);
        }

        if (type == "episode" && tvdbId > 0 && season >= 0 && episode > 0)
        {
            var s = (await Sonarr.Get($"/series?tvdbId={tvdbId}", ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault()
                    ?? throw new KeyNotFoundException("the series is not in Sonarr");
            var ep = await FindEpisode(Sonarr, (int)s["id"]!, season!.Value, episode!.Value, ct).ConfigureAwait(false);
            return ("episode", 0, (int)s["id"]!, (int)ep["id"]!);
        }

        throw new ArgumentException("type must be movie (tmdbId) or episode (tvdbId, season, episode)");
    }

    public async Task<object> SubtitleSearch(string type, int? tmdbId, int? tvdbId, int? season, int? episode, CancellationToken ct)
    {
        var ids = await BazarrIds(type, tmdbId, tvdbId, season, episode, ct).ConfigureAwait(false);
        var path = ids.Kind == "movie" ? $"/providers/movies?radarrid={ids.MovieId}" : $"/providers/episodes?episodeid={ids.EpisodeId}";
        var res = await Bazarr.Get(path, ct).ConfigureAwait(false);
        var candidates = (res?["data"] as JsonArray ?? new JsonArray()).Where(c => c is not null).Select(c => new
        {
            id = (string?)c!["subtitle"],
            provider = (string?)c["provider"],
            language = (string?)c["language"],
            hearingImpaired = string.Equals(c["hearing_impaired"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase),
            forced = string.Equals(c["forced"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase),
            score = (double?)c["score"] ?? 0,
            releaseInfo = (c["release_info"] as JsonArray ?? new JsonArray()).Select(x => x?.ToString()).ToList(),
            originalFormat = string.Equals(c["original_format"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase),
        }).ToList();
        return new { candidates };
    }

    public sealed class SubtitleDownload
    {
        public string Type { get; set; } = string.Empty;

        public int? TmdbId { get; set; }

        public int? TvdbId { get; set; }

        public int? Season { get; set; }

        public int? Episode { get; set; }

        public string Id { get; set; } = string.Empty;

        public string Provider { get; set; } = string.Empty;

        public bool HearingImpaired { get; set; }

        public bool Forced { get; set; }

        /// <summary>Bazarr's original_format flag of the candidate (spec 3.8).</summary>
        public bool OriginalFormat { get; set; }
    }

    /// <summary>Bazarr's view of one movie/episode: its subtitles and the profile's missing ones.</summary>
    private async Task<(JsonNode? Item, (string Kind, int MovieId, int SeriesId, int EpisodeId) Ids)> BazarrItem(string type, int? tmdbId, int? tvdbId, int? season, int? episode, CancellationToken ct)
    {
        var ids = await BazarrIds(type, tmdbId, tvdbId, season, episode, ct).ConfigureAwait(false);
        var path = ids.Kind == "movie" ? $"/movies?radarrid%5B%5D={ids.MovieId}" : $"/episodes?episodeid%5B%5D={ids.EpisodeId}";
        var item = (await Bazarr.Get(path, ct).ConfigureAwait(false))?["data"] is JsonArray { Count: > 0 } data ? data[0] : null;
        return (item, ids);
    }

    internal static List<string> Codes(JsonNode? list) =>
        (list as JsonArray ?? new JsonArray()).Select(s => (string?)s?["code2"]).Where(c => !string.IsNullOrEmpty(c)).Select(c => c!).Distinct().ToList();

    /// <summary>Spec 3.8: the languages the Bazarr profile wants that are there, and those missing.</summary>
    public async Task<object> SubtitleState(string type, int? tmdbId, int? tvdbId, int? season, int? episode, CancellationToken ct)
    {
        var (item, _) = await BazarrItem(type, tmdbId, tvdbId, season, episode, ct).ConfigureAwait(false);
        if (item is null)
        {
            throw new KeyNotFoundException("Bazarr does not know this title yet");
        }

        return new { have = Codes(item["subtitles"]), missing = Codes(item["missing_subtitles"]) };
    }

    public sealed class SubtitleSearchRequest
    {
        public string Type { get; set; } = string.Empty;

        public int? TmdbId { get; set; }

        public int? TvdbId { get; set; }

        public int? Season { get; set; }

        public int? Episode { get; set; }

        /// <summary>Languages (code2) to search; empty means every missing one.</summary>
        public List<string> Languages { get; set; } = new();
    }

    /// <summary>
    /// Spec 3.8: Bazarr's own automatic search (its "Search" button) for missing languages, in the
    /// background; the app asks SubtitleState afterwards.
    /// </summary>
    public async Task SubtitleSearchMissing(SubtitleSearchRequest r, CancellationToken ct)
    {
        var (item, ids) = await BazarrItem(r.Type, r.TmdbId, r.TvdbId, r.Season, r.Episode, ct).ConfigureAwait(false);
        if (item is null)
        {
            throw new KeyNotFoundException("Bazarr does not know this title yet");
        }

        var missing = (item["missing_subtitles"] as JsonArray ?? new JsonArray()).Where(m => m is not null).Select(m => m!).ToList();
        var want = r.Languages.Count == 0 ? missing.Select(m => (string?)m["code2"]).Where(c => c is not null).Select(c => c!).Distinct().ToList() : r.Languages;
        var bazarr = Bazarr;
        _ = Task.Run(async () =>
        {
            foreach (var lang in want)
            {
                // hi/forced as the profile asks for that language (from Bazarr's missing list).
                var m = missing.FirstOrDefault(x => string.Equals((string?)x["code2"], lang, StringComparison.OrdinalIgnoreCase));
                var form = new Dictionary<string, string>
                {
                    ["language"] = lang,
                    ["forced"] = string.Equals(m?["forced"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase) ? "True" : "False",
                    ["hi"] = string.Equals(m?["hi"]?.ToString(), "True", StringComparison.OrdinalIgnoreCase) ? "True" : "False",
                };
                try
                {
                    if (ids.Kind == "movie")
                    {
                        form["radarrid"] = ids.MovieId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        await bazarr.PatchForm("/movies/subtitles", form, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        form["seriesid"] = ids.SeriesId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        form["episodeid"] = ids.EpisodeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        await bazarr.PatchForm("/episodes/subtitles", form, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is UpstreamException or OperationCanceledException)
                {
                    _log.LogInformation("Tortugarr: Bazarr search for {Lang} found nothing or failed: {Message}", lang, e.Message);
                }
            }
        }, CancellationToken.None);
    }

    public async Task SubtitleGet(SubtitleDownload s, CancellationToken ct)
    {
        var ids = await BazarrIds(s.Type, s.TmdbId, s.TvdbId, s.Season, s.Episode, ct).ConfigureAwait(false);
        var form = new Dictionary<string, string>
        {
            ["hi"] = s.HearingImpaired ? "True" : "False",
            ["forced"] = s.Forced ? "True" : "False",
            ["original_format"] = s.OriginalFormat ? "True" : "False",
            ["provider"] = s.Provider,
            ["subtitle"] = s.Id,
        };
        if (ids.Kind == "movie")
        {
            form["radarrid"] = ids.MovieId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Bazarr.PostForm("/providers/movies", form, ct).ConfigureAwait(false);
        }
        else
        {
            form["seriesid"] = ids.SeriesId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            form["episodeid"] = ids.EpisodeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Bazarr.PostForm("/providers/episodes", form, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>A feature switched off on this server; becomes 403 feature_off.</summary>
public sealed class FeatureOffException : Exception
{
    public FeatureOffException(string message)
        : base(message)
    {
    }
}

/// <summary>qBittorrent already has the release (spec 3.3); becomes 409 already_in_client. Nothing is deleted.</summary>
public sealed class AlreadyInClientException : Exception
{
    public AlreadyInClientException(string downloadId, string category, double progress, string state)
        : base($"qBittorrent already has this release (category {(category.Length > 0 ? category : "none")}, {Math.Floor(progress * 100)} %).")
    {
        DownloadId = downloadId;
        Category = category;
        Progress = progress;
        State = state;
    }

    public string DownloadId { get; }

    public string Category { get; }

    public double Progress { get; }

    public string State { get; }
}

/// <summary>The search found nothing and the service has no active indexer (spec 3.2); the job fails with no_indexers.</summary>
public sealed class NoIndexersException : Exception
{
    public NoIndexersException(string message)
        : base(message)
    {
    }
}

/// <summary>The release is no longer in the search results / the *arr's cache; becomes 409 search_expired.</summary>
public sealed class SearchExpiredException : Exception
{
    public SearchExpiredException()
        : base("search again - the release is no longer in Sonarr/Radarr's search cache")
    {
    }
}
