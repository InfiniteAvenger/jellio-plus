using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Jellio.Helpers;

/// <summary>Where an anime database entry lives on TVDB / TMDB / IMDb.</summary>
/// <param name="Movie">Whether the entry is a movie.</param>
/// <param name="ImdbIds">IMDb ids.</param>
/// <param name="TvdbId">TVDB series id.</param>
/// <param name="TmdbTvId">TMDB tv id.</param>
/// <param name="TmdbMovieIds">TMDB movie ids.</param>
/// <param name="Season">TVDB season the entry maps to, or null when it uses absolute numbering.</param>
/// <param name="EpisodeOffset">Episodes to add to the entry's episode number within that season.</param>
internal sealed record AnimeMap(bool Movie, string[] ImdbIds, int? TvdbId, int? TmdbTvId, int[] TmdbMovieIds, int? Season, int EpisodeOffset);

/// <summary>
/// Maps Kitsu / MyAnimeList / AniList / AniDB ids (used by anime addons such as Anime Kitsu) to
/// TVDB / TMDB / IMDb ids using the Fribb anime-lists mapping, cached on disk and refreshed weekly.
/// </summary>
internal static class AnimeMapping
{
    private const string SourceUrl = "https://raw.githubusercontent.com/Fribb/anime-lists/master/anime-list-full.json";
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static readonly Dictionary<string, string> SourceKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kitsu"] = "kitsu_id",
        ["mal"] = "mal_id",
        ["anilist"] = "anilist_id",
        ["anidb"] = "anidb_id",
    };

    private static Dictionary<string, AnimeMap>? _maps;
    private static DateTime _loadedAt;

    /// <summary>Gets the id prefixes this mapping understands.</summary>
    internal static IEnumerable<string> Prefixes => SourceKeys.Keys;

    /// <summary>Looks up an anime database id.</summary>
    /// <param name="source">kitsu, mal, anilist or anidb.</param>
    /// <param name="id">Numeric id in that database.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mapping, or null when unknown.</returns>
    internal static async Task<AnimeMap?> FindAsync(string source, int id, CancellationToken ct)
    {
        var maps = await GetMapsAsync(ct).ConfigureAwait(false);
        return maps.TryGetValue($"{source.ToLowerInvariant()}:{id}", out var map) ? map : null;
    }

    private static string? CachePath => Plugin.Instance == null ? null : Path.Combine(Plugin.Instance.DataFolderPath, "anime-list-full.json");

    private static async Task<Dictionary<string, AnimeMap>> GetMapsAsync(CancellationToken ct)
    {
        if (_maps != null && DateTime.UtcNow - _loadedAt < MaxAge)
        {
            return _maps;
        }

        await Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_maps != null && DateTime.UtcNow - _loadedAt < MaxAge)
            {
                return _maps;
            }

            var path = CachePath;
            string? json = null;
            if (path != null && File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < MaxAge)
            {
                json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            }

            if (json == null)
            {
                try
                {
                    json = await Http.GetStringAsync(SourceUrl, ct).ConfigureAwait(false);
                    if (path != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        await File.WriteAllTextAsync(path, json, ct).ConfigureAwait(false);
                    }

                    LogBuffer.AddLog("[Anime] Downloaded anime id mapping", LogLevel.Info);
                }
                catch (HttpRequestException ex) when (path != null && File.Exists(path))
                {
                    LogBuffer.AddLog($"[Anime] Mapping refresh failed, using cached copy: {ex.Message}", LogLevel.Warning);
                    json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                }
            }

            _maps = Parse(json);
            _loadedAt = DateTime.UtcNow;
            return _maps;
        }
        finally
        {
            Lock.Release();
        }
    }

    private static Dictionary<string, AnimeMap> Parse(string json)
    {
        var result = new Dictionary<string, AnimeMap>(StringComparer.Ordinal);
        if (JsonNode.Parse(json) is not JsonArray entries)
        {
            return result;
        }

        foreach (var e in entries.OfType<JsonObject>())
        {
            var tmdb = e["themoviedb_id"] as JsonObject;
            var map = new AnimeMap(
                string.Equals(e["type"]?.GetValue<string>(), "MOVIE", StringComparison.OrdinalIgnoreCase),
                Strings(e["imdb_id"]).Where(s => s.StartsWith("tt", StringComparison.Ordinal)).ToArray(),
                Int(e["tvdb_id"]),
                Ints(tmdb?["tv"]).Cast<int?>().FirstOrDefault(),
                Ints(tmdb?["movie"]).ToArray(),
                Int((e["season"] as JsonObject)?["tvdb"]),
                Int((e["episode_offset"] as JsonObject)?["tvdb"]) ?? 0);
            foreach (var (prefix, key) in SourceKeys)
            {
                if (Int(e[key]) is int id)
                {
                    result[$"{prefix}:{id}"] = map;
                }
            }
        }

        return result;
    }

    private static int? Int(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static IEnumerable<int> Ints(JsonNode? node) => node switch
    {
        JsonArray a => a.Select(Int).Where(i => i != null).Select(i => i!.Value),
        JsonValue => Int(node) is int i ? [i] : [],
        _ => [],
    };

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonArray a => a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s != null)!,
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        _ => [],
    };
}
