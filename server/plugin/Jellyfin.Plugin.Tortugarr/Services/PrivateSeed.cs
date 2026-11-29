using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tortugarr.Services;

/// <summary>
/// Private-tracker seeding (2026-11-27). Tortugarr stops every
/// finished torrent so Radarr/Sonarr MOVE the file into the library in seconds, and they then
/// remove the torrent. On a private tracker that is a hit-and-run. So for a private torrent:
///
/// 1. While it downloads, its .torrent is kept (qBittorrent's export).
/// 2. Radarr/Sonarr import (move) and remove it as before; nothing changes for them.
/// 3. The torrent is added again in its own category (Radarr/Sonarr do not watch it, so they can
///    never remove it, let alone with the library file), its files renamed to where the import
///    put them, files that were not imported skipped, checked against the library file, and
///    started with no share limit.
/// 4. It stops after <see cref="Configuration.PluginConfiguration.PrivateSeedMinDays"/> days once
///    the ratio reaches <see cref="Configuration.PluginConfiguration.PrivateSeedRatio"/>, or after
///    <see cref="Configuration.PluginConfiguration.PrivateSeedMaxDays"/> days in any case.
///    Stopping removes the torrent only: the library file is never deleted here.
/// </summary>
public static class PrivateSeedPlan
{
    /// <summary>One library: its folder as Radarr/Sonarr and this plugin see it, and as the torrent client sees it.</summary>
    public readonly record struct Root(string Local, string Remote);

    /// <summary>A file the import put into the library: where it came from and where it went.</summary>
    public readonly record struct Import(string Dropped, string Imported);

    /// <summary>How to seed a torrent again from the library.</summary>
    public sealed record Plan(string SavePath, List<(int Index, string From, string To)> Renames, List<int> Skip);

    /// <summary>
    /// The libraries from IncomingRoots ("kind|remote|local" lines, local ending in /.incoming):
    /// the library is the folder that holds .incoming, on both sides.
    /// </summary>
    public static List<Root> LibraryRoots(string incomingRoots)
    {
        var roots = new List<Root>();
        foreach (var line in (incomingRoots ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            if (p.Length != 3)
            {
                continue;
            }

            var local = p[2].TrimEnd('/');
            var remote = p[1].TrimEnd('\\', '/');
            if (!local.EndsWith("/.incoming", StringComparison.Ordinal))
            {
                continue;
            }

            var cut = Math.Max(remote.LastIndexOf('\\'), remote.LastIndexOf('/'));
            if (cut <= 0 || !remote[(cut + 1)..].Equals(".incoming", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var root = new Root(local[..^"/.incoming".Length], remote[..cut]);
            if (!roots.Contains(root))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    private static string Slashes(string path) => path.Replace('\\', '/');

    /// <summary>
    /// Matches the torrent's files to what the import moved, by the end of the path the import
    /// took the file from. Null when nothing matches or the files ended up in different
    /// libraries (then the torrent is not seeded again).
    /// </summary>
    public static Plan? Make(IReadOnlyList<string> torrentFiles, IReadOnlyList<Import> imports, IReadOnlyList<Root> roots)
    {
        var renames = new List<(int, string, string)>();
        var skip = new List<int>();
        Root? used = null;
        for (var i = 0; i < torrentFiles.Count; i++)
        {
            var name = Slashes(torrentFiles[i]).TrimStart('/');
            var hit = imports.FirstOrDefault(m => Slashes(m.Dropped).EndsWith("/" + name, StringComparison.Ordinal) || Slashes(m.Dropped) == name);
            if (hit.Imported is null)
            {
                skip.Add(i);
                continue;
            }

            var imported = Slashes(hit.Imported);
            var root = roots.Where(r => imported.StartsWith(r.Local + "/", StringComparison.Ordinal))
                .OrderByDescending(r => r.Local.Length).Cast<Root?>().FirstOrDefault();
            if (root is null || (used is not null && used != root))
            {
                return null;
            }

            used = root;
            renames.Add((i, torrentFiles[i], imported[(root.Value.Local.Length + 1)..]));
        }

        return used is null || renames.Count == 0 ? null : new Plan(used.Value.Remote, renames, skip);
    }

    /// <summary>The ratio this torrent has given back: uploaded over what it took (its size).</summary>
    public static double Ratio(long uploaded, long size) => size > 0 ? (double)uploaded / size : 0;

    /// <summary>Stop when the maximum time is up, or after the minimum time once the ratio is reached.</summary>
    /// <summary>
    /// Added to the seeding category but never started: the attempt to seed it again stopped
    /// half way (2026-11-27, qBittorrent 5.3 refused the share limits). A finished attempt
    /// set its own ratio limit to -1 (none); one that stopped half way still has the global one.
    /// </summary>
    public static bool HalfAdded(System.Text.Json.Nodes.JsonNode t) =>
        (double?)t["ratio_limit"] != -1
        && ((string?)t["state"] ?? string.Empty) is "stoppedDL" or "pausedDL" or "stoppedUP" or "pausedUP";

    public static bool ShouldStop(TimeSpan seeding, double ratio, double target, int minDays, int maxDays) =>
        seeding >= TimeSpan.FromDays(Math.Max(maxDays, minDays))
        || (seeding >= TimeSpan.FromDays(minDays) && ratio >= target);
}

/// <summary>What <see cref="PrivateSeedService"/> remembers per private torrent (private-seed/state.json).</summary>
public sealed class PrivateSeedEntry
{
    public string Hash { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The Radarr/Sonarr category it was downloaded in.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>Its size, which is also what it took from the tracker (for the ratio).</summary>
    public long Size { get; set; }

    /// <summary>"saved" (.torrent kept, waiting for the import) or "seeding" (added again).</summary>
    public string Phase { get; set; } = "saved";

    public DateTimeOffset SavedAt { get; set; }

    public DateTimeOffset? SeedingSince { get; set; }

    /// <summary>When qBittorrent first said the library file is missing (the title was deleted).</summary>
    public DateTimeOffset? MissingSince { get; set; }

    /// <summary>Set once something went wrong and the admin was told.</summary>
    public bool Warned { get; set; }

    /// <summary>After a failed attempt to seed it again, the next one waits until this.</summary>
    public DateTimeOffset? RetryAt { get; set; }
}

/// <summary>Runs <see cref="PrivateSeedPlan"/> against qBittorrent, Radarr and Sonarr.</summary>
public sealed class PrivateSeedService : Microsoft.Extensions.Hosting.IHostedService
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>A kept torrent whose import never shows up is forgotten after this.</summary>
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(2);

    /// <summary>The library file missing this long (the title was deleted): the torrent goes.</summary>
    internal static readonly TimeSpan MissingFor = TimeSpan.FromHours(1);

    /// <summary>How long a failed attempt to seed again waits before the next one.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly TortugarrService _svc;
    private readonly ILogger<PrivateSeedService> _log;
    private readonly AdminNotice _notice;
    private readonly HashSet<string> _public = new(StringComparer.Ordinal);
    private readonly string? _dir;
    private Dictionary<string, PrivateSeedEntry> _entries = new(StringComparer.Ordinal);
    private CancellationTokenSource? _stop;

    public PrivateSeedService(TortugarrService svc, ILogger<PrivateSeedService> log, AdminNotice notice)
    {
        _svc = svc;
        _log = log;
        _notice = notice;
        _dir = Plugin.Instance is { } p ? Path.Combine(p.DataFolderPath, "private-seed") : null;
        Load();
    }

    private static Configuration.PluginConfiguration Cfg => Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await RunAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.LogDebug(e, "Tortugarr: private seeding pass skipped");
                }

                await Task.Delay(Every, token).ConfigureAwait(false);
            }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        return Task.CompletedTask;
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        var cfg = Cfg;
        if (!cfg.PrivateSeedEnabled || _dir is null || cfg.DownloadClientType != "qbittorrent" || _svc.Qbit is not QbitClient q)
        {
            return;
        }

        var all = (await q.ListAll(ct).ConfigureAwait(false)).OfType<JsonObject>().ToList();
        await KeepPrivateTorrents(q, cfg, all, ct).ConfigureAwait(false);
        await SeedImported(q, cfg, all, ct).ConfigureAwait(false);
        await StopFinished(q, cfg, all, ct).ConfigureAwait(false);
    }

    private static string HashOf(JsonObject t) => ((string?)t["hash"] ?? string.Empty).ToLowerInvariant();

    /// <summary>Step 1: keep the .torrent of every private Radarr/Sonarr download.</summary>
    private async Task KeepPrivateTorrents(QbitClient q, Configuration.PluginConfiguration cfg, List<JsonObject> all, CancellationToken ct)
    {
        foreach (var t in all)
        {
            var hash = HashOf(t);
            var category = (string?)t["category"] ?? string.Empty;
            if (hash.Length == 0 || _public.Contains(hash) || _entries.ContainsKey(hash)
                || (category != cfg.MovieCategory && category != cfg.TvCategory)
                || t["has_metadata"]?.GetValue<bool>() == false)
            {
                continue;
            }

            var isPrivate = t["private"] is JsonValue pv && pv.TryGetValue<bool>(out var b)
                ? b
                : (await q.Properties(hash, ct).ConfigureAwait(false))?["is_private"]?.GetValue<bool>() == true;
            if (!isPrivate)
            {
                _public.Add(hash);
                continue;
            }

            var bytes = await q.Export(hash, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                continue; // no metadata yet: next pass
            }

            Directory.CreateDirectory(_dir!);
            await File.WriteAllBytesAsync(TorrentPath(hash), bytes, ct).ConfigureAwait(false);
            _entries[hash] = new PrivateSeedEntry
            {
                Hash = hash, Name = (string?)t["name"] ?? hash, Category = category,
                Size = TorrentClient.L(t["size"]), SavedAt = DateTimeOffset.UtcNow,
            };
            Save();
            _log.LogInformation("Tortugarr: private torrent {Name} kept, it seeds again from the library after the import", _entries[hash].Name);
        }
    }

    /// <summary>Step 3: once Radarr/Sonarr imported and removed it, add it again on the library file.</summary>
    private async Task SeedImported(QbitClient q, Configuration.PluginConfiguration cfg, List<JsonObject> all, CancellationToken ct)
    {
        foreach (var e in _entries.Values.Where(e => e.Phase == "saved").ToList())
        {
            var now = all.FirstOrDefault(t => HashOf(t) == e.Hash);
            if (now is not null)
            {
                if ((string?)now["category"] == cfg.PrivateSeedCategory && PrivateSeedPlan.HalfAdded(now))
                {
                    // Added again but never started (the attempt failed half way): take it away,
                    // without the library file, so the next pass does every step again.
                    await q.Delete(e.Hash, deleteFiles: false, ct).ConfigureAwait(false);
                    continue;
                }

                if ((string?)now["category"] == cfg.PrivateSeedCategory)
                {
                    e.Phase = "seeding";
                    e.SeedingSince ??= DateTimeOffset.UtcNow;
                    Save();
                }
                else if (DateTimeOffset.UtcNow - e.SavedAt > ForgetAfter)
                {
                    Forget(e, "still with Radarr/Sonarr after two days");
                }

                continue; // still downloading or not imported yet
            }

            if (e.RetryAt is { } retry && DateTimeOffset.UtcNow < retry)
            {
                continue;
            }

            var imports = await ImportsFor(e, cfg, ct).ConfigureAwait(false);
            if (imports.Count == 0)
            {
                if (DateTimeOffset.UtcNow - e.SavedAt > ForgetAfter)
                {
                    Forget(e, "removed without an import");
                }

                continue;
            }

            try
            {
                await Reseed(q, cfg, e, imports, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is UpstreamException or HttpRequestException or IOException)
            {
                // A torrent added but not started would otherwise stay stopped for good.
                try
                {
                    await q.Delete(e.Hash, deleteFiles: false, ct).ConfigureAwait(false);
                }
                catch (Exception again) when (again is UpstreamException or HttpRequestException or IOException)
                {
                    _log.LogDebug(again, "Tortugarr: could not take {Name} away after the failed attempt", e.Name);
                }

                e.RetryAt = DateTimeOffset.UtcNow + RetryAfter;
                Save();
                await WarnOnce(e, $"could not seed it again (tries again in {RetryAfter.TotalMinutes:0} minutes): {ex.Message}", ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The files the import moved for this download, from Radarr's or Sonarr's history.</summary>
    private async Task<List<PrivateSeedPlan.Import>> ImportsFor(PrivateSeedEntry e, Configuration.PluginConfiguration cfg, CancellationToken ct)
    {
        var arr = e.Category == cfg.MovieCategory ? _svc.Radarr : _svc.Sonarr;
        var history = await arr.Get($"/history?downloadId={e.Hash.ToUpperInvariant()}&pageSize=200", ct).ConfigureAwait(false);
        var records = history?["records"] as JsonArray ?? history as JsonArray ?? new JsonArray();
        return records
            .Where(r => (string?)r?["eventType"] == "downloadFolderImported")
            .Select(r => new PrivateSeedPlan.Import((string?)r?["data"]?["droppedPath"] ?? string.Empty, (string?)r?["data"]?["importedPath"] ?? string.Empty))
            .Where(m => m.Dropped.Length > 0 && m.Imported.Length > 0)
            .ToList();
    }

    private async Task Reseed(QbitClient q, Configuration.PluginConfiguration cfg, PrivateSeedEntry e, List<PrivateSeedPlan.Import> imports, CancellationToken ct)
    {
        var roots = PrivateSeedPlan.LibraryRoots(cfg.IncomingRoots);
        var bytes = await File.ReadAllBytesAsync(TorrentPath(e.Hash), ct).ConfigureAwait(false);

        // The library root the first imported file is in: the torrent is added there, then its
        // files are renamed to the imported paths (relative to that root).
        var first = imports.Select(m => m.Imported.Replace('\\', '/'))
            .Select(p => roots.Where(r => p.StartsWith(r.Local + "/", StringComparison.Ordinal)).OrderByDescending(r => r.Local.Length).Cast<PrivateSeedPlan.Root?>().FirstOrDefault())
            .FirstOrDefault(r => r is not null);
        if (first is null)
        {
            await WarnOnce(e, "the imported file is in a library Tortugarr does not know", ct).ConfigureAwait(false);
            return;
        }

        await q.EnsureCategory(cfg.PrivateSeedCategory, ct).ConfigureAwait(false);
        await q.AddStopped(bytes, cfg.PrivateSeedCategory, first.Value.Remote, ct).ConfigureAwait(false);
        List<(string Name, long Size)>? files = null;
        for (var i = 0; i < 20 && files is null; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            files = await q.Files(e.Hash, ct).ConfigureAwait(false);
        }

        var plan = files is null ? null : PrivateSeedPlan.Make(files.Select(f => f.Name).ToList(), imports, roots);
        if (plan is null)
        {
            // Nothing to seed from: take the added torrent away again (it has no data of its own).
            await q.Delete(e.Hash, deleteFiles: false, ct).ConfigureAwait(false);
            await WarnOnce(e, "its files could not be matched to the imported files", ct).ConfigureAwait(false);
            return;
        }

        foreach (var (_, from, to) in plan.Renames)
        {
            if (from.Replace('\\', '/') != to)
            {
                await q.RenameFile(e.Hash, from, to, ct).ConfigureAwait(false);
            }
        }

        await q.FilePriority(e.Hash, plan.Skip, 0, ct).ConfigureAwait(false);
        await q.SeedWithoutLimits(e.Hash, ct).ConfigureAwait(false);
        await q.Recheck(new[] { e.Hash }, ct).ConfigureAwait(false);
        await q.Start(new[] { e.Hash }, ct).ConfigureAwait(false);
        e.Phase = "seeding";
        e.SeedingSince = DateTimeOffset.UtcNow;
        Save();
        _log.LogInformation(
            "Tortugarr: {Name} seeds again from the library ({Files} file(s), {Skipped} skipped) until ratio {Ratio} after {Min} days, at most {Max} days",
            e.Name, plan.Renames.Count, plan.Skip.Count, cfg.PrivateSeedRatio, cfg.PrivateSeedMinDays, cfg.PrivateSeedMaxDays);
    }

    /// <summary>Step 4: remove seeding torrents that are done. The library file always stays.</summary>
    private async Task StopFinished(QbitClient q, Configuration.PluginConfiguration cfg, List<JsonObject> all, CancellationToken ct)
    {
        foreach (var t in all.Where(t => (string?)t["category"] == cfg.PrivateSeedCategory))
        {
            var hash = HashOf(t);
            _entries.TryGetValue(hash, out var e);
            var state = (string?)t["state"] ?? string.Empty;
            if (state == "missingFiles")
            {
                if (e is not null && e.MissingSince is null)
                {
                    e.MissingSince = DateTimeOffset.UtcNow;
                    Save();
                }

                if (e?.MissingSince is { } since && DateTimeOffset.UtcNow - since >= MissingFor)
                {
                    await Remove(q, hash, e, "the library file is gone (title deleted)", ct).ConfigureAwait(false);
                }

                continue;
            }

            if (state.StartsWith("checking", StringComparison.Ordinal))
            {
                continue;
            }

            var seeding = TimeSpan.FromSeconds(TorrentClient.L(t["seeding_time"]));
            var size = e?.Size > 0 ? e.Size : TorrentClient.L(t["size"]);
            var ratio = PrivateSeedPlan.Ratio(TorrentClient.L(t["uploaded"]), size);
            if (PrivateSeedPlan.ShouldStop(seeding, ratio, cfg.PrivateSeedRatio, cfg.PrivateSeedMinDays, cfg.PrivateSeedMaxDays))
            {
                await Remove(q, hash, e, $"seeded {seeding.TotalDays:0.#} days, ratio {ratio:0.00}", ct).ConfigureAwait(false);
            }
        }
    }

    private async Task Remove(QbitClient q, string hash, PrivateSeedEntry? e, string why, CancellationToken ct)
    {
        // Never with its files: they are the library's.
        await q.Delete(hash, deleteFiles: false, ct).ConfigureAwait(false);
        _log.LogInformation("Tortugarr: stopped seeding {Name}: {Why} (the library file stays)", e?.Name ?? hash, why);
        if (e is not null)
        {
            Forget(e, null);
        }
    }

    private async Task WarnOnce(PrivateSeedEntry e, string what, CancellationToken ct)
    {
        _log.LogWarning("Tortugarr: private torrent {Name}: {What}", e.Name, what);
        if (e.Warned)
        {
            return;
        }

        e.Warned = true;
        Save();
        await _notice.PostAsync("Private seeding", $"{e.Name} is not seeding",
            $"Tortugarr kept this private-tracker download to seed it from the library, but {what}. "
            + "Seed it by hand if the tracker needs it.", LogLevel.Warning).ConfigureAwait(false);
    }

    private void Forget(PrivateSeedEntry e, string? why)
    {
        if (why is not null)
        {
            _log.LogInformation("Tortugarr: private torrent {Name} forgotten: {Why}", e.Name, why);
        }

        _entries.Remove(e.Hash);
        try
        {
            File.Delete(TorrentPath(e.Hash));
        }
        catch (IOException)
        {
        }

        Save();
    }

    private string TorrentPath(string hash) => Path.Combine(_dir!, hash + ".torrent");

    private string StatePath => Path.Combine(_dir!, "state.json");

    private void Load()
    {
        if (_dir is null || !File.Exists(StatePath))
        {
            return;
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<PrivateSeedEntry>>(File.ReadAllText(StatePath)) ?? new();
            _entries = list.Where(e => e.Hash.Length > 0).ToDictionary(e => e.Hash, StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _log.LogWarning("Tortugarr: private seeding state unreadable, starting empty: {Error}", e.Message);
        }
    }

    private void Save()
    {
        if (_dir is null)
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(_entries.Values.ToList(), Json));
    }
}
