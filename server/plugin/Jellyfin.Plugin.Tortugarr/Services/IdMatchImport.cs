using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tortugarr.Services;

/// <summary>
/// Imports downloads that Sonarr or Radarr found the title for but will not import by themselves.
///
/// 2026-12-03: a release found under its original title (OriginalTitleSearch) is handed to the arr
/// with the series or movie id. The arr grabs it, but when the download is done it stops with
/// "Found matching series via grab history, but release was matched to series by ID. Automatic
/// import is not possible." (Vikinger.Vs.Nazister.S01 for "Vikings vs Nazis"). The arr itself has
/// already matched every file then; it only wants a person to confirm. This service confirms: it
/// asks the arr's manual import for that download and imports the files the arr has no objection
/// to, exactly as the arr's own Manual Import screen would.
/// </summary>
public static class IdMatchImportPlan
{
    private static readonly Regex MatchedById = new(@"matched to (series|movie) by ID", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The download ids in the queue that are blocked only because the arr matched them by id.</summary>
    public static List<string> Blocked(JsonNode? queue)
    {
        var records = queue?["records"] as JsonArray ?? queue as JsonArray ?? new JsonArray();
        var ids = new List<string>();
        foreach (var r in records)
        {
            if (r is null || !string.Equals((string?)r["trackedDownloadState"], "importBlocked", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = (string?)r["downloadId"];
            if (string.IsNullOrEmpty(id) || ids.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var messages = (r["statusMessages"] as JsonArray ?? new JsonArray())
                .SelectMany(m => (m?["messages"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? string.Empty));
            if (messages.Any(MatchedById.IsMatch))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// The arr's ManualImport command for the files of one download that the arr matched and has no
    /// rejections for; null when there is none. A file the arr objects to is left for a person.
    /// </summary>
    public static JsonObject? Command(JsonNode? manualImport, bool isMovie, string downloadId)
    {
        var files = new JsonArray();
        foreach (var f in manualImport as JsonArray ?? new JsonArray())
        {
            if (f is null || (f["rejections"] as JsonArray)?.Count > 0)
            {
                continue;
            }

            var file = new JsonObject
            {
                ["path"] = (string?)f["path"],
                ["folderName"] = (string?)f["folderName"],
                ["quality"] = f["quality"]?.DeepClone(),
                ["languages"] = f["languages"]?.DeepClone(),
                ["releaseGroup"] = (string?)f["releaseGroup"],
                ["indexerFlags"] = f["indexerFlags"]?.DeepClone(),
                ["downloadId"] = downloadId,
            };
            if (isMovie)
            {
                if ((int?)f["movie"]?["id"] is not int movieId)
                {
                    continue;
                }

                file["movieId"] = movieId;
            }
            else
            {
                var episodes = (f["episodes"] as JsonArray ?? new JsonArray()).Select(e => (int?)e?["id"]).OfType<int>().ToList();
                if ((int?)f["series"]?["id"] is not int seriesId || episodes.Count == 0)
                {
                    continue;
                }

                file["seriesId"] = seriesId;
                file["episodeIds"] = new JsonArray(episodes.Select(e => (JsonNode)e).ToArray());
                file["releaseType"] = (string?)f["releaseType"];
            }

            files.Add(file);
        }

        return files.Count == 0 ? null : new JsonObject { ["name"] = "ManualImport", ["importMode"] = "auto", ["files"] = files };
    }
}

/// <summary>Every minute: imports the downloads Sonarr and Radarr blocked only for being matched by id (<see cref="IdMatchImportPlan"/>).</summary>
public sealed class IdMatchImport : Microsoft.Extensions.Hosting.IHostedService
{
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    /// <summary>A download is tried again only after this, so a file the arr keeps refusing is not hammered.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly TortugarrService _svc;
    private readonly ILogger<IdMatchImport> _log;
    private readonly Dictionary<string, DateTimeOffset> _tried = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _stop;

    public IdMatchImport(TortugarrService svc, ILogger<IdMatchImport> log)
    {
        _svc = svc;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                foreach (var isMovie in new[] { false, true })
                {
                    try
                    {
                        await PassAsync(isMovie ? _svc.Radarr : _svc.Sonarr, isMovie, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        _log.LogDebug(e, "Tortugarr: id-match import pass failed");
                    }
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

    private async Task PassAsync(ArrClient arr, bool isMovie, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var id in IdMatchImportPlan.Blocked(await arr.Get("/queue?pageSize=200", ct).ConfigureAwait(false)))
        {
            if (_tried.TryGetValue(id, out var last) && now - last < RetryAfter)
            {
                continue;
            }

            _tried[id] = now;
            var files = await arr.Get($"/manualimport?downloadId={Uri.EscapeDataString(id)}&filterExistingFiles=false", ct, 120).ConfigureAwait(false);
            if (IdMatchImportPlan.Command(files, isMovie, id) is not { } command)
            {
                _log.LogInformation("Tortugarr: {Arr} download {Id} is matched by id but has no file it would import; left for a person", arr.Name, id);
                continue;
            }

            await arr.Post("/command", command, ct).ConfigureAwait(false);
            _log.LogInformation("Tortugarr: {Arr} download {Id} was matched by id only; imported {Count} file(s) for it", arr.Name, id, ((JsonArray)command["files"]!).Count);
        }
    }
}
