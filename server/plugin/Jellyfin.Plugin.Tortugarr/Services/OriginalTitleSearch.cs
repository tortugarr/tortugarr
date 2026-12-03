using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Tortugarr.Services;

/// <summary>
/// A second search under the original title (2026-12-03). Radarr and Sonarr search by the English
/// title, and an indexer that only searches by text never finds a release named in the original
/// language: "Vikings vs Nazis" found nothing while the tracker had "Vikinger.Vs.Nazister.S01". The
/// plugin then asks Prowlarr for the original title itself, keeps only releases that really are
/// this title (and this season, episode or year), applies the arr's release profiles to them as
/// the arr would, and grabs one through the arr's release push with the title's id, so the arr
/// files it under the right series or movie.
/// </summary>
internal static class OriginalTitleSearch
{
    /// <summary>Prowlarr categories: TV and Movies.</summary>
    public const int TvCategory = 5000;

    public const int MovieCategory = 2000;

    /// <summary>
    /// The text to search for, or null when the original title adds nothing (empty, or the same
    /// as the title the arr already searched with).
    /// </summary>
    public static string? QueryFor(string? originalTitle, string? title, string kind, int? season, int? episode)
    {
        if (string.IsNullOrWhiteSpace(originalTitle))
        {
            return null;
        }

        var orig = originalTitle.Trim();
        if (Variants(orig).Overlaps(Variants(title ?? string.Empty)))
        {
            return null;
        }

        return kind switch
        {
            "episode" when season is int s && episode is int e => $"{orig} S{s:00}E{e:00}",
            "season" when season is int s => $"{orig} S{s:00}",
            _ => orig,
        };
    }

    /// <summary>
    /// Every text to search for. An episode is searched as itself and as its season, because a
    /// Nordic tracker often has only the season pack (2026-12-03: "Vikingane S01E01" found nothing,
    /// "Vikingane S01" found six packs).
    /// </summary>
    public static List<string> QueriesFor(string? originalTitle, string? title, string kind, int? season, int? episode)
    {
        var list = new List<string>();
        if (QueryFor(originalTitle, title, kind, season, episode) is { } first)
        {
            list.Add(first);
            if (kind == "episode" && QueryFor(originalTitle, title, "season", season, null) is { } pack)
            {
                list.Add(pack);
            }
        }

        return list;
    }

    /// <summary>The season a release is the whole of ("Vikingane.S01.NORWEGiAN..." is 1); null for an episode or a movie.</summary>
    public static int? PackSeason(string releaseTitle) =>
        EpisodeTag.Match(releaseTitle) is { Success: true } se && !se.Groups[2].Success
            ? int.Parse(se.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// The release is this title: its name starts with the original title (accents folded), and it
    /// is the asked season pack, the asked episode or the pack of its season, or a movie of about
    /// the right year.
    /// </summary>
    public static bool Matches(string releaseTitle, string originalTitle, string kind, int? season, int? episode, int? year)
    {
        var rel = Fold(releaseTitle);
        if (!Variants(originalTitle).Any(v => v.Length > 0 && rel.StartsWith(v, StringComparison.Ordinal)))
        {
            return false;
        }

        var se = EpisodeTag.Match(releaseTitle);
        switch (kind)
        {
            case "season":
                // A season pack of that season: S01 with no episode number after it.
                return se.Success && int.Parse(se.Groups[1].Value, CultureInfo.InvariantCulture) == season && !se.Groups[2].Success;
            case "episode":
                // The episode itself, or the pack of its season: grabbing the pack downloads the
                // whole season, which is all the tracker may have.
                return se.Success
                    && int.Parse(se.Groups[1].Value, CultureInfo.InvariantCulture) == season
                    && (!se.Groups[2].Success || int.Parse(se.Groups[2].Value, CultureInfo.InvariantCulture) == episode);
            default:
                if (se.Success)
                {
                    return false; // a series, not the movie
                }

                if (year is int y && Year.Match(releaseTitle) is { Success: true } m)
                {
                    return Math.Abs(int.Parse(m.Value, CultureInfo.InvariantCulture) - y) <= 1;
                }

                return true;
        }
    }

    /// <summary>
    /// The arr's indexers that come from Prowlarr, by Prowlarr indexer id: the arr's own id and name
    /// (the base URL ends in the Prowlarr id, http://prowlarr:9696/11/).
    /// </summary>
    public static Dictionary<int, (int ArrId, string Name)> ArrIndexersByProwlarrId(JsonArray arrIndexers)
    {
        var map = new Dictionary<int, (int, string)>();
        foreach (var a in arrIndexers)
        {
            if (a?["fields"] is not JsonArray fields || (int?)a["id"] is not int arrId)
            {
                continue;
            }

            var baseUrl = fields.FirstOrDefault(f => (string?)f?["name"] == "baseUrl")?["value"]?.ToString();
            var m = baseUrl is null ? null : ProwlarrIdInUrl.Match(baseUrl);
            if (m is { Success: true } && int.TryParse(m.Groups[1].Value, out var prowlarrId))
            {
                map[prowlarrId] = (arrId, (string?)a["name"] ?? string.Empty);
            }
        }

        return map;
    }

    /// <summary>Prowlarr's address as the arr reaches it (http://prowlarr:9696), from its first Prowlarr indexer.</summary>
    public static string? ProwlarrBaseOf(JsonArray arrIndexers)
    {
        foreach (var a in arrIndexers)
        {
            var baseUrl = (a?["fields"] as JsonArray)?.FirstOrDefault(f => (string?)f?["name"] == "baseUrl")?["value"]?.ToString();
            if (baseUrl is not null && ProwlarrIdInUrl.Match(baseUrl) is { Success: true } m)
            {
                return baseUrl[..m.Index];
            }
        }

        return null;
    }

    /// <summary>
    /// One Prowlarr search result as a release of the arr: the arr's indexer id and name, and the
    /// rejections the arr's release profiles would give it. Null for a result from an indexer the
    /// arr does not have (it could not grab it), or one without a link.
    /// </summary>
    public static ArrRelease? FromProwlarr(JsonNode n, IReadOnlyDictionary<int, (int ArrId, string Name)> indexers, JsonArray releaseProfiles, Func<string, string>? forArr = null)
    {
        if ((int?)n["indexerId"] is not int prowlarrId || !indexers.TryGetValue(prowlarrId, out var idx))
        {
            return null;
        }

        static string S(JsonNode? x) => x?.GetValue<object>()?.ToString() ?? string.Empty;
        var title = S(n["title"]);
        var download = forArr is null ? S(n["downloadUrl"]) : forArr(S(n["downloadUrl"]));
        var magnet = S(n["magnetUrl"]);
        if (title.Length == 0 || (download.Length == 0 && magnet.Length == 0))
        {
            return null;
        }

        var (quality, resolution) = QualityOf(title);
        return new ArrRelease
        {
            Guid = S(n["guid"]),
            IndexerId = idx.ArrId,
            Indexer = idx.Name,
            Title = title,
            Size = (long?)n["size"] ?? 0,
            Seeders = (int?)n["seeders"],
            Leechers = (int?)n["leechers"],
            Protocol = S(n["protocol"]),
            DownloadUrl = download,
            MagnetUrl = magnet,
            PublishDate = DateTimeOffset.TryParse(S(n["publishDate"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null,
            Quality = quality,
            Resolution = resolution,
            Rejections = ProfileRejections(title, idx.ArrId, releaseProfiles),
            SeasonPack = EpisodeTag.Match(title) is { Success: true } se && !se.Groups[2].Success,
            InfoHash = S(n["infoHash"]),
            ViaOriginalTitle = true,
        };
    }

    /// <summary>
    /// What the arr's release profiles say about a title from this indexer, in the arr's own words
    /// (the plugin's hard-rejection list matches them): every enabled profile for all indexers
    /// (indexerId 0) or this one; "required" needs one term, "ignored" allows none. A term is a
    /// /regex/ with flags or a plain text, both case-insensitive.
    /// </summary>
    public static List<string> ProfileRejections(string title, int arrIndexerId, JsonArray profiles)
    {
        var rejections = new List<string>();
        foreach (var p in profiles)
        {
            if (p is null || (bool?)p["enabled"] == false)
            {
                continue;
            }

            var indexerId = (int?)p["indexerId"] ?? 0;
            if (indexerId != 0 && indexerId != arrIndexerId)
            {
                continue;
            }

            var required = Terms(p["required"]);
            if (required.Count > 0 && !required.Any(t => TermMatches(t, title)))
            {
                rejections.Add($"Does not contain one of the required terms: {string.Join(", ", required)}");
            }

            var ignored = Terms(p["ignored"]).Where(t => TermMatches(t, title)).ToList();
            if (ignored.Count > 0)
            {
                rejections.Add($"Contains one or more terms which are not allowed: {string.Join(", ", ignored)}");
            }
        }

        return rejections;
    }

    /// <summary>The arr's quality name and resolution, guessed from the release name.</summary>
    public static (string Quality, int Resolution) QualityOf(string title)
    {
        var res = Resolution.Match(title) is { Success: true } r ? int.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var source = Regex.IsMatch(title, @"\b(blu-?ray|bdrip|brrip|remux)\b", RegexOptions.IgnoreCase) ? "Bluray"
            : Regex.IsMatch(title, @"\bweb-?rip\b", RegexOptions.IgnoreCase) ? "WEBRip"
            : Regex.IsMatch(title, @"\bweb(-?dl)?\b", RegexOptions.IgnoreCase) ? "WEBDL"
            : Regex.IsMatch(title, @"\bhdtv\b", RegexOptions.IgnoreCase) ? "HDTV"
            : string.Empty;
        var name = source.Length > 0 && res > 0 ? $"{source}-{res}p" : res > 0 ? $"{res}p" : source;
        return (name, res);
    }

    /// <summary>The arr's POST /release/push body: the release and the title it belongs to.</summary>
    public static Dictionary<string, object?> PushBody(ReleaseDto r, bool isMovie, int arrId)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = r.Title,
            ["protocol"] = "torrent",
            ["size"] = r.Size,
            ["indexer"] = r.Indexer,
            ["indexerId"] = r.IndexerId,
            ["publishDate"] = (r.PublishDate ?? DateTimeOffset.UtcNow).ToString("o", CultureInfo.InvariantCulture),
        };
        if (r.DownloadUrl.Length > 0)
        {
            body["downloadUrl"] = r.DownloadUrl;
        }
        else
        {
            body["magnetUrl"] = r.MagnetUrl;
        }

        body[isMovie ? "movieId" : "seriesId"] = arrId;
        return body;
    }

    /// <summary>
    /// The link with Prowlarr's address as the arr reaches it. Prowlarr writes its links with the
    /// address the plugin asked it at, which the arr may not reach (localhost in another container).
    /// </summary>
    public static string ForArr(string link, string pluginProwlarrUrl, string? arrProwlarrBase)
    {
        if (string.IsNullOrEmpty(link) || string.IsNullOrEmpty(arrProwlarrBase)
            || !Uri.TryCreate(link, UriKind.Absolute, out var l) || !Uri.TryCreate(arrProwlarrBase, UriKind.Absolute, out var a)
            || !Uri.TryCreate(pluginProwlarrUrl, UriKind.Absolute, out var p))
        {
            return link;
        }

        if (!string.Equals(l.Authority, p.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return link;
        }

        return new UriBuilder(l) { Scheme = a.Scheme, Host = a.Host, Port = a.Port }.Uri.ToString();
    }

    private static List<string> Terms(JsonNode? node) => node is JsonArray a
        ? a.Select(t => t?.GetValue<object>()?.ToString() ?? string.Empty).Where(t => t.Length > 0).ToList()
        : new List<string>();

    internal static bool TermMatches(string term, string title)
    {
        var m = RegexTerm.Match(term);
        if (m.Success)
        {
            var options = m.Groups[2].Value.Contains('i', StringComparison.Ordinal) ? RegexOptions.IgnoreCase : RegexOptions.None;
            try
            {
                return Regex.IsMatch(title, m.Groups[1].Value, options, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        return title.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Lower case, accents folded, only letters and digits.</summary>
    internal static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            switch (ch)
            {
                // Folded here as well, not only by Normalize: without ICU (.NET's invariant
                // globalization mode, as in a container without libicu) FormD leaves them whole,
                // and "Pa.Sporet" never matched "På sporet" (2026-12-03).
                case 'å' or 'ä' or 'à' or 'á' or 'â': sb.Append('a'); break;
                case 'ö' or 'ó' or 'ò' or 'ô': sb.Append('o'); break;
                case 'é' or 'è' or 'ê' or 'ë': sb.Append('e'); break;
                case 'ü' or 'ú': sb.Append('u'); break;
                case 'í' or 'ï': sb.Append('i'); break;
                case 'ø': sb.Append('o'); break;
                case 'æ': sb.Append("ae"); break;
                case 'ß': sb.Append("ss"); break;
                default:
                    if (char.IsLetterOrDigit(ch))
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>The folded title and its Nordic spellings (ø as oe, å as aa), as release names write them.</summary>
    private static HashSet<string> Variants(string s)
    {
        var lower = s.ToLowerInvariant();
        return new HashSet<string>(StringComparer.Ordinal)
        {
            Fold(s),
            Fold(lower.Replace("ø", "oe", StringComparison.Ordinal).Replace("å", "aa", StringComparison.Ordinal).Replace("æ", "ae", StringComparison.Ordinal)),
        };
    }

    private static readonly Regex EpisodeTag = new(@"\bS(\d{1,2})(?:E(\d{1,3}))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Year = new(@"\b(19|20)\d{2}\b", RegexOptions.Compiled);

    private static readonly Regex Resolution = new(@"\b(2160|1080|720|576|480)[pi]\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RegexTerm = new(@"^/(.+)/([a-z]*)$", RegexOptions.Compiled);

    private static readonly Regex ProwlarrIdInUrl = new(@"/(\d+)/?$", RegexOptions.Compiled);
}
