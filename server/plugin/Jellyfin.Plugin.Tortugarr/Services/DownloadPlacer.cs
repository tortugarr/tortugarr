using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tortugarr.Services;

/// <summary>
/// Where downloads go when there is more than one drive, counting what is still on its way.
///
/// 2026-11-30: a batch of grabs at night (three Banshee seasons, Stargate, 12 12 12) all went to
/// H: within two minutes. The drive to fill was chosen on free space alone, and qBittorrent does
/// not reserve space, so every grab saw H: as roomy: 109 GB were sent to a drive with less than
/// that, it filled up, the three seasons stopped with an error and took all three download slots,
/// so nothing downloaded at all. The category was only pointed again every three minutes.
/// </summary>
public static class DownloadPlacement
{
    /// <summary>A download that has written less than this is still cheap to move.</summary>
    public const long MovableBelow = 2L << 30;

    public sealed record Torrent(string Hash, string Name, string SavePath, long Left, long Done, long AddedOn);

    public sealed record Move(string Hash, string Name, string From, string To);

    /// <summary>The root a client path is in (case and slashes ignored), or null.</summary>
    public static string? RootOf(string path, IEnumerable<string> roots)
    {
        var p = Norm(path);
        return roots.FirstOrDefault(r => p == Norm(r) || p.StartsWith(Norm(r) + "/", StringComparison.Ordinal));
    }

    private static string Norm(string path) => path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();

    /// <summary>Bytes still to come per root from the given unfinished downloads.</summary>
    public static Dictionary<string, long> Pending(IEnumerable<Torrent> torrents, IReadOnlyCollection<string> roots)
    {
        var pending = roots.ToDictionary(r => r, _ => 0L, StringComparer.Ordinal);
        foreach (var t in torrents)
        {
            if (RootOf(t.SavePath, roots) is { } r)
            {
                pending[r] += Math.Max(0, t.Left);
            }
        }

        return pending;
    }

    /// <summary>
    /// Oldest first, each unfinished download is counted against its drive. One that no longer
    /// fits there (free minus what is ahead of it would drop under the floor) and has written
    /// little is moved to the drive to fill, counting what is already headed there.
    /// </summary>
    public static List<Move> Plan(IEnumerable<Torrent> torrents, IReadOnlyList<(string Remote, long Free)> roots, long floor)
    {
        var names = roots.Select(r => r.Remote).ToList();
        var committed = names.ToDictionary(r => r, _ => 0L, StringComparer.Ordinal);
        var moves = new List<Move>();
        var mine = torrents.Select(t => (t, Root: RootOf(t.SavePath, names))).Where(x => x.Root is not null).ToList();

        // Downloads too far along to move count first, wherever they are.
        foreach (var (t, root) in mine.Where(x => x.t.Done >= MovableBelow))
        {
            committed[root!] += Math.Max(0, t.Left);
        }

        foreach (var (t, root) in mine.Where(x => x.t.Done < MovableBelow).OrderBy(x => x.t.AddedOn))
        {
            var left = Math.Max(0, t.Left);
            var free = roots.First(r => r.Remote == root).Free;
            if (left == 0 || free - committed[root!] - left >= floor)
            {
                committed[root!] += left;
                continue;
            }

            var i = TortugarrService.FillFirst(roots, r => r.Free - committed[r.Remote], left, floor);
            var target = i < 0 ? root! : roots[i].Remote;
            committed[target] += left;
            if (target != root)
            {
                moves.Add(new Move(t.Hash, t.Name, root!, target));
            }
        }

        return moves;
    }

    public static Torrent? From(JsonNode? t)
    {
        // A torrent qBittorrent is moving still reports its old folder until it is done; it is
        // already on its way, so it is not planned again (2026-11-30: asked to move every pass).
        if (t is null || ((double?)t["progress"] ?? 0) >= 1 || (string?)t["state"] == "moving")
        {
            return null;
        }

        return new Torrent(
            (string?)t["hash"] ?? string.Empty,
            (string?)t["name"] ?? string.Empty,
            (string?)t["save_path"] ?? string.Empty,
            TorrentClient.L(t["amount_left"]),
            TorrentClient.L(t["completed"]),
            TorrentClient.L(t["added_on"]));
    }
}

/// <summary>Every 20 seconds: moves new downloads off an overcommitted drive and points the
/// movie and series categories at the drive to fill, counting what is still to come.</summary>
public sealed class DownloadPlacer : Microsoft.Extensions.Hosting.IHostedService
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(20);
    private readonly TortugarrService _svc;
    private readonly ILogger<DownloadPlacer> _log;
    private CancellationTokenSource? _stop;
    private bool _preferencesSet;

    public DownloadPlacer(TortugarrService svc, ILogger<DownloadPlacer> log)
    {
        _svc = svc;
        _log = log;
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
                    await PassAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.LogDebug(e, "Tortugarr: download placement pass failed");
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

    private async Task PassAsync(CancellationToken ct)
    {
        var c = Cfg;
        if (c.DownloadClientType != "qbittorrent")
        {
            return;
        }

        if (!_preferencesSet)
        {
            await _svc.Qbit.EnsurePreferences(ct).ConfigureAwait(false);
            _preferencesSet = true;
        }

        var all = await _svc.Qbit.ListAll(ct).ConfigureAwait(false);
        foreach (var category in new[] { c.MovieCategory, c.TvCategory })
        {
            var roots = TortugarrService.RootsFor(category, c);
            if (roots.Count < 2)
            {
                continue;
            }

            // Category folders: I:\-=Serier=-\.incoming -> I:\-=Serier=-\.incoming\sonarr.
            var sized = roots
                .Select(r => (Remote: TortugarrService.CategoryPath(r.Remote, category), Free: TortugarrService.FreeBytes(r.Local)))
                .Where(r => r.Free is not null)
                .Select(r => (r.Remote, Free: r.Free!.Value))
                .ToList();
            if (sized.Count < 2)
            {
                continue;
            }

            var torrents = all
                .Where(t => (string?)t?["category"] == category)
                .Select(DownloadPlacement.From)
                .OfType<DownloadPlacement.Torrent>()
                .ToList();
            foreach (var group in DownloadPlacement.Plan(torrents, sized, c.FillFloorBytes).GroupBy(m => m.To))
            {
                await _svc.Qbit.SetLocation(group.Select(m => m.Hash), group.Key, ct).ConfigureAwait(false);
                foreach (var m in group)
                {
                    _log.LogInformation("Tortugarr: {Name} moved from {From} to {To}: its drive would have run out of space", m.Name, m.From, m.To);
                }
            }

            await _svc.PointCategoryAtDriveToFill(category, 0, ct, onlyWhenChanged: true).ConfigureAwait(false);
        }
    }
}
