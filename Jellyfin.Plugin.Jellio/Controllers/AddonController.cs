using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Jellio.Helpers;
using Jellyfin.Plugin.Jellio.Models;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Jellio.Controllers;

[ApiController]
[ConfigAuthorize]
[Route("jellio/{config}")]
[Produces(MediaTypeNames.Application.Json)]
public class AddonController : ControllerBase
{
    private readonly IUserManager _userManager;
    private readonly IUserViewManager _userViewManager;
    private readonly IDtoService _dtoService;
    private readonly ILibraryManager _libraryManager;
    private static readonly HttpClient _httpClient = new();

    public AddonController(
        IUserManager userManager,
        IUserViewManager userViewManager,
        IDtoService dtoService,
        ILibraryManager libraryManager
    )
    {
        _userManager = userManager;
        _userViewManager = userViewManager;
        _dtoService = dtoService;
        _libraryManager = libraryManager;
    }

    private async Task<string?> GetTitleFromCinemeta(string imdbId, string type)
    {
        try
        {
            var stremioType = type == "movie" ? "movie" : "series";
            var response = await _httpClient.GetAsync($"https://v3-cinemeta.strem.io/meta/{stremioType}/tt{imdbId}.json");
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
                if (doc.RootElement.TryGetProperty("meta", out var meta) &&
                    meta.TryGetProperty("name", out var name))
                {
                    return name.GetString();
                }
            }
        }
        catch
        {
            // If Cinemeta fails, we'll just return null
        }

        return null;
    }

    private string GetBaseUrl(string? overrideBaseUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideBaseUrl))
        {
            return overrideBaseUrl!.TrimEnd('/');
        }

        return $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
    }

    private static MetaDto MapToMeta(
        BaseItemDto dto,
        StremioType stremioType,
        string baseUrl,
        bool includeDetails = false
    )
    {
        string? releaseInfo = null;
        if (dto.PremiereDate.HasValue)
        {
            var premiereYear = dto.PremiereDate.Value.Year.ToString(CultureInfo.InvariantCulture);
            releaseInfo = premiereYear;
            if (stremioType == StremioType.Series)
            {
                releaseInfo += "-";
                if (dto.Status != "Continuing" && dto.EndDate.HasValue)
                {
                    var endYear = dto.EndDate.Value.Year.ToString(CultureInfo.InvariantCulture);
                    if (premiereYear != endYear)
                    {
                        releaseInfo += endYear;
                    }
                }
            }
        }

        var meta = new MetaDto
        {
            Id = dto.ProviderIds.TryGetValue("Imdb", out var idVal) ? idVal : $"jellio:{dto.Id}",
            Type = stremioType.ToString().ToLower(CultureInfo.InvariantCulture),
            Name = dto.Name,
            Poster = $"{baseUrl}/Items/{dto.Id}/Images/Primary",
            PosterShape = "poster",
            Genres = dto.Genres,
            Description = dto.Overview,
            ImdbRating = dto.CommunityRating?.ToString("F1", CultureInfo.InvariantCulture),
            ReleaseInfo = releaseInfo,
        };

        if (includeDetails)
        {
            meta.Runtime =
                dto.RunTimeTicks.HasValue && dto.RunTimeTicks.Value != 0
                    ? $"{dto.RunTimeTicks.Value / 600000000} min"
                    : null;
            meta.Logo = dto.ImageTags.ContainsKey(ImageType.Logo)
                ? $"{baseUrl}/Items/{dto.Id}/Images/Logo"
                : null;
            meta.Background =
                dto.BackdropImageTags.Length != 0
                    ? $"{baseUrl}/Items/{dto.Id}/Images/Backdrop/0"
                    : null;
            meta.Released = dto.PremiereDate?.ToString("o");
        }

        return meta;
    }

    private OkObjectResult GetStreamsResult(Guid userId, IReadOnlyList<BaseItem> items, string authToken)
    {
        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            LogBuffer.AddLog($"[Stream] User not found: {userId}", LogLevel.Warning);
            return Ok(new { streams = Array.Empty<object>() });
        }

        LogBuffer.AddLog($"[Stream] Processing {items.Count} item(s) for user {user.Username}", LogLevel.Info);
        var baseUrl = GetBaseUrl();
        LogBuffer.AddLog($"[Stream] Base URL: {baseUrl}", LogLevel.Info);
        var dtoOptions = new DtoOptions(true);
        var dtos = _dtoService.GetBaseItemDtos(items, dtoOptions, user);
        LogBuffer.AddLog($"[Stream] Got {dtos.Count} DTO(s)", LogLevel.Info);

        var streams = dtos.SelectMany(dto =>
        {
            int mediaSourceCount = 0;
            if (dto.MediaSources != null)
            {
                mediaSourceCount = dto.MediaSources.Count();
            }

            LogBuffer.AddLog($"[Stream] Processing DTO: {dto.Name} (Id: {dto.Id}, MediaSources: {mediaSourceCount})", LogLevel.Info);
            if (dto.MediaSources == null)
            {
                return Enumerable.Empty<StreamDto>();
            }

            return dto.MediaSources.SelectMany(source =>
            {
                var key = Uri.EscapeDataString(authToken);
                var audio = source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == source.DefaultAudioStreamIndex)
                    ?? source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Audio);
                var audioCodec = audio?.Codec ?? string.Empty;
                var result = new List<StreamDto>
                {
                    new StreamDto
                    {
                        Url = $"{baseUrl}/videos/{dto.Id}/stream?static=true&mediaSourceId={source.Id}&ApiKey={key}",
                        Name = "Jellio",
                        Description = $"{source.Name}\nOriginal file",
                        BehaviorHints = new StreamBehaviorHints { NotWebReady = true, VideoSize = source.Size, Filename = Path.GetFileName(source.Path) },
                    },
                };
                if (NeedsAudioConversion(audioCodec))
                {
                    result.Add(new StreamDto
                    {
                        Url = $"{baseUrl}/videos/{dto.Id}/stream?mediaSourceId={source.Id}&ApiKey={key}&AudioCodec=aac&TranscodingMaxAudioChannels=2&CopyTimestamps=true",
                        Name = "Jellio",
                        Description = $"{source.Name}\nAudio converted ({audioCodec.ToUpperInvariant()} to AAC stereo)",
                        BehaviorHints = new StreamBehaviorHints { NotWebReady = true },
                    });
                }

                LogBuffer.AddLog($"[Stream] {dto.Name} ({dto.Id}): {source.Name}, audio {audioCodec}, {result.Count} stream(s)", LogLevel.Info);
                return result;
            });
        }).ToList();

        LogBuffer.AddLog($"[Stream] Returning {streams.Count} stream(s)", LogLevel.Info);
        return Ok(new { streams });
    }

    private static bool NeedsAudioConversion(string codec) =>
        codec.StartsWith("dts", StringComparison.OrdinalIgnoreCase)
        || codec.Equals("truehd", StringComparison.OrdinalIgnoreCase)
        || codec.Equals("mlp", StringComparison.OrdinalIgnoreCase);

    [HttpGet("manifest.json")]
    public IActionResult GetManifest([ConfigFromBase64Json] ConfigModel config)
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;

        var userLibraries = LibraryHelper.GetUserLibraries(userId, _userManager, _userViewManager, _dtoService);
        userLibraries = Array.FindAll(userLibraries, l => config.LibrariesGuids.Contains(l.Id));
        if (userLibraries.Length != config.LibrariesGuids.Count)
        {
            return NotFound();
        }

        var catalogs = userLibraries.Select(lib =>
        {
            return new
            {
                type = lib.CollectionType switch
                {
                    CollectionType.movies => "movie",
                    CollectionType.tvshows => "series",
                    _ => null,
                },
                id = lib.Id.ToString(),
                name = $"{lib.Name} | {config.ServerName}",
                extra = new[]
                {
                    new { name = "skip", isRequired = false },
                    new { name = "search", isRequired = false },
                },
            };
        });

        var catalogNames = userLibraries.Select(l => l.Name).ToList();
        var descriptionText = $"Play movies and series from {config.ServerName}: {string.Join(", ", catalogNames)}";
        var manifest = new
        {
            id = "com.stremio.jellio",
            version = "0.0.1",
            name = "Jellio",
            description = descriptionText,
            resources = new object[]
            {
                "catalog",
                "stream",
                new
                {
                    name = "meta",
                    types = new[] { "movie", "series" },
                    idPrefixes = new[] { "jellio" },
                },
            },
            types = new[] { "movie", "series" },
            idPrefixes = new[] { "tt", "jellio", "tmdb" }.Concat(AnimeMapping.Prefixes).ToArray(),
            contactEmail = "support@jellio.stream",
            behaviorHints = new { configurable = true },
            catalogs,
        };

        return Ok(manifest);
    }

    [HttpGet("catalog/{stremioType}/{catalogId:guid}/{extra}.json")]
    [HttpGet("catalog/{stremioType}/{catalogId:guid}.json")]
    public IActionResult GetCatalog(
        [ConfigFromBase64Json] ConfigModel config,
        StremioType stremioType,
        Guid catalogId,
        string? extra = null
    )
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;

        var userLibraries = LibraryHelper.GetUserLibraries(userId, _userManager, _userViewManager, _dtoService);
        var catalogLibrary = Array.Find(userLibraries, l => l.Id == catalogId);
        if (catalogLibrary == null)
        {
            return NotFound();
        }

        var item = _libraryManager.GetParentItem(catalogLibrary.Id, userId);
        if (item is not Folder folder)
        {
            folder = _libraryManager.GetUserRootFolder();
        }

        var extras =
            extra
                ?.Split('&')
                .Select(e => e.Split('='))
                .Where(parts => parts.Length == 2)
                .ToDictionary(parts => parts[0], parts => parts[1])
            ?? new Dictionary<string, string>();

        int startIndex =
            extras.TryGetValue("skip", out var skipValue)
            && int.TryParse(skipValue, out var parsedSkip)
                ? parsedSkip
                : 0;
        extras.TryGetValue("search", out var searchTerm);

        var dtoOptions = new DtoOptions
        {
            Fields = [ItemFields.ProviderIds, ItemFields.Overview, ItemFields.Genres],
        };

        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        var query = new InternalItemsQuery(user)
        {
            Recursive = true, // need this for search to work
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Limit = 100,
            StartIndex = startIndex,
            SearchTerm = searchTerm,
            ParentId = catalogLibrary.Id,
            DtoOptions = dtoOptions,
        };
        var result = folder.GetItems(query);
        var dtos = _dtoService.GetBaseItemDtos(result.Items, dtoOptions, user);
    var baseUrl = GetBaseUrl();
        var metas = dtos.Select(dto => MapToMeta(dto, stremioType, baseUrl));

        return Ok(new { metas });
    }

    [HttpGet("meta/{stremioType}/jellio:{mediaId:guid}.json")]
    public IActionResult GetMeta(
        [ConfigFromBase64Json] ConfigModel config,
        StremioType stremioType,
        Guid mediaId
    )
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;

        var item = _libraryManager.GetItemById<BaseItem>(mediaId, userId);
        if (item == null)
        {
            return NotFound();
        }

        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        var dtoOptions = new DtoOptions
        {
            Fields = [ItemFields.ProviderIds, ItemFields.Overview, ItemFields.Genres],
        };
        var dto = _dtoService.GetBaseItemDto(item, dtoOptions, user);
        var baseUrl = GetBaseUrl();
        var meta = MapToMeta(dto, stremioType, baseUrl, includeDetails: true);

        if (stremioType is StremioType.Series)
        {
            if (item is not Series series)
            {
                return BadRequest();
            }

            var episodes = series.GetEpisodes(user, dtoOptions, false).ToList();
            var seriesItemOptions = new DtoOptions { Fields = [ItemFields.Overview] };
            var dtos = _dtoService.GetBaseItemDtos(episodes, seriesItemOptions, user);
            var videos = dtos.Select(episode => new VideoDto
            {
                Id = $"jellio:{episode.Id}",
                Title = episode.Name,
                Thumbnail = $"{baseUrl}/Items/{episode.Id}/Images/Primary",
                Available = true,
                Episode = episode.IndexNumber ?? 0,
                Season = episode.ParentIndexNumber ?? 0,
                Overview = episode.Overview,
                Released = episode.PremiereDate?.ToString("o"),
            });
            meta.Videos = videos;
        }

        return Ok(new { meta });
    }

    [HttpGet("stream/{stremioType}/jellio:{mediaId:guid}.json")]
    public IActionResult GetStream(
        [ConfigFromBase64Json] ConfigModel config,
        StremioType stremioType,
        Guid mediaId
    )
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        LogBuffer.AddLog($"[Stream] Stream request for {stremioType} with ID: {mediaId}", LogLevel.Info);

        var item = _libraryManager.GetItemById<BaseItem>(mediaId, userId);
        if (item == null)
        {
            LogBuffer.AddLog($"[Stream] Item not found: {mediaId}", LogLevel.Warning);
            // If the item isn't in the library, we can't resolve provider IDs here.
            // Let Stremio fall back to IMDB-based stream routes which include IDs for request flow.
            return Ok(new { streams = Array.Empty<object>() });
        }

        LogBuffer.AddLog($"[Stream] Found item: {item.Name} (Type: {item.GetType().Name}, Id: {item.Id})", LogLevel.Info);
        var result = GetStreamsResult(userId, [item], config.AuthToken);
        LogBuffer.AddLog($"[Stream] Returning stream result for {item.Name}", LogLevel.Info);
        return result;
    }

    [HttpGet("stream/movie/tt{imdbId}.json")]
    public async Task<IActionResult> GetStreamImdbMovie(
        [ConfigFromBase64Json] ConfigModel config,
        string imdbId
    )
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;

        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        var query = new InternalItemsQuery(user)
        {
            HasAnyProviderId = new Dictionary<string, string> { ["Imdb"] = $"tt{imdbId}" },
            IncludeItemTypes = [BaseItemKind.Movie],
        };
        var items = _libraryManager.GetItemList(query);

        if (items.Count == 0)
        {
            // No local stream found; provide a Jellyseerr request stream if configured
            if (config.JellyseerrEnabled && !string.IsNullOrWhiteSpace(config.JellyseerrUrl))
            {
                var title = await GetTitleFromCinemeta(imdbId, "movie");
                if (!string.IsNullOrWhiteSpace(title))
                {
                    var baseUrl = GetBaseUrl(config.PublicBaseUrl);
                    var requestUrl = $"{baseUrl}/jellio/{Request.RouteValues["config"]}/jellyseerr?type=movie&imdbId=tt{imdbId}&title={Uri.EscapeDataString(title)}";
                    var streams = new[]
                    {
                        new { url = requestUrl, name = "📥 Request via Jellyseerr", description = "Click to send request to Jellyseerr" }
                    };
                    return Ok(new { streams });
                }
            }

            return Ok(new { streams = Array.Empty<object>() });
        }

        return GetStreamsResult(userId, items, config.AuthToken);
    }

    [HttpGet("stream/series/tt{imdbId}:{seasonNum:int}:{episodeNum:int}.json")]
    public async Task<IActionResult> GetStreamImdbTv(
        [ConfigFromBase64Json] ConfigModel config,
        string imdbId,
        int seasonNum,
        int episodeNum
    )
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        LogBuffer.AddLog($"[Stream] TV Episode request: IMDB={imdbId}, Season={seasonNum}, Episode={episodeNum}", LogLevel.Info);

        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            LogBuffer.AddLog($"[Stream] User not found: {userId}", LogLevel.Warning);
            return Unauthorized();
        }

        var seriesQuery = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Series],
            HasAnyProviderId = new Dictionary<string, string> { ["Imdb"] = $"tt{imdbId}" },
        };
        var seriesItems = _libraryManager.GetItemList(seriesQuery);
        LogBuffer.AddLog($"[Stream] Found {seriesItems.Count} series with IMDB tt{imdbId}", LogLevel.Info);

        if (seriesItems.Count == 0)
        {
            LogBuffer.AddLog($"[Stream] Series not found for IMDB tt{imdbId}", LogLevel.Warning);
            // Series not found - show Jellyseerr option if enabled
            if (config.JellyseerrEnabled && !string.IsNullOrWhiteSpace(config.JellyseerrUrl))
            {
                var title = await GetTitleFromCinemeta(imdbId, "tv");
                if (!string.IsNullOrWhiteSpace(title))
                {
                    var baseUrl = GetBaseUrl(config.PublicBaseUrl);
                    var requestUrl = $"{baseUrl}/jellio/{Request.RouteValues["config"]}/jellyseerr?type=tv&imdbId=tt{imdbId}&title={Uri.EscapeDataString(title)}&season={seasonNum}&episode={episodeNum}";
                    var streams = new[]
                    {
                        new { url = requestUrl, name = "📥 Request via Jellyseerr", description = "Click to send request to Jellyseerr" }
                    };
                    return Ok(new { streams });
                }
            }

            return Ok(new { streams = Array.Empty<object>() });
        }

        var seriesIds = seriesItems.Select(s => s.Id).ToArray();
        LogBuffer.AddLog($"[Stream] Series IDs: {string.Join(", ", seriesIds)}", LogLevel.Info);

        var episodeQuery = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = seriesIds,
            ParentIndexNumber = seasonNum,
            IndexNumber = episodeNum,
        };
        var episodeItems = _libraryManager.GetItemList(episodeQuery);
        LogBuffer.AddLog($"[Stream] Found {episodeItems.Count} episode(s) for Season {seasonNum}, Episode {episodeNum}", LogLevel.Info);

        if (episodeItems.Count == 0)
        {
            LogBuffer.AddLog($"[Stream] Episode not found: Season {seasonNum}, Episode {episodeNum}", LogLevel.Warning);
            // Episode not found - show Jellyseerr option if enabled
            if (config.JellyseerrEnabled && !string.IsNullOrWhiteSpace(config.JellyseerrUrl))
            {
                var title = await GetTitleFromCinemeta(imdbId, "tv");
                if (!string.IsNullOrWhiteSpace(title))
                {
                    var baseUrl = GetBaseUrl(config.PublicBaseUrl);
                    var requestUrl = $"{baseUrl}/jellio/{Request.RouteValues["config"]}/jellyseerr?type=tv&imdbId=tt{imdbId}&title={Uri.EscapeDataString(title)}&season={seasonNum}&episode={episodeNum}";
                    var streams = new[]
                    {
                        new { url = requestUrl, name = "📥 Request via Jellyseerr", description = "Click to send request to Jellyseerr" }
                    };
                    return Ok(new { streams });
                }
            }

            return Ok(new { streams = Array.Empty<object>() });
        }

        LogBuffer.AddLog($"[Stream] Returning streams for {episodeItems.Count} episode(s)", LogLevel.Info);
        return GetStreamsResult(userId, episodeItems, config.AuthToken);
    }

    [HttpGet("stream/movie/tmdb:{tmdbId:int}.json")]
    public IActionResult GetStreamTmdbMovie([ConfigFromBase64Json] ConfigModel config, int tmdbId)
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        var ids = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(CultureInfo.InvariantCulture) };
        var items = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Movie], HasAnyProviderId = ids });
        return GetStreamsResult(userId, items, config.AuthToken);
    }

    [HttpGet("stream/series/tmdb:{tmdbId:int}:{seasonNum:int}:{episodeNum:int}.json")]
    public IActionResult GetStreamTmdbTv([ConfigFromBase64Json] ConfigModel config, int tmdbId, int seasonNum, int episodeNum)
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        var ids = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(CultureInfo.InvariantCulture) };
        return GetStreamsResult(userId, FindEpisodes(user, ids, seasonNum, episodeNum), config.AuthToken);
    }

    [HttpGet("stream/{stremioType}/{source:regex(^(kitsu|mal|anilist|anidb)$)}:{animeId:int}.json")]
    [HttpGet("stream/{stremioType}/{source:regex(^(kitsu|mal|anilist|anidb)$)}:{animeId:int}:{episodeNum:int}.json")]
    public async Task<IActionResult> GetStreamAnime([ConfigFromBase64Json] ConfigModel config, string stremioType, string source, int animeId, int? episodeNum = null)
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return Unauthorized();
        }

        AnimeMap? map;
        try
        {
            map = await AnimeMapping.FindAsync(source, animeId, HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            LogBuffer.AddLog($"[Anime] Mapping unavailable: {ex.Message}", LogLevel.Warning);
            return Ok(new { streams = Array.Empty<object>() });
        }

        if (map == null)
        {
            LogBuffer.AddLog($"[Anime] No mapping for {source}:{animeId}", LogLevel.Info);
            return Ok(new { streams = Array.Empty<object>() });
        }

        var imdb = map.ImdbIds.FirstOrDefault();
        if (episodeNum == null || map.Movie)
        {
            var movieIds = new Dictionary<string, string>();
            if (imdb != null)
            {
                movieIds["Imdb"] = imdb;
            }

            if (map.TmdbMovieIds.Length > 0)
            {
                movieIds["Tmdb"] = map.TmdbMovieIds[0].ToString(CultureInfo.InvariantCulture);
            }

            var movies = movieIds.Count == 0 ? [] : _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Movie], HasAnyProviderId = movieIds });
            if (movies.Count == 0 && imdb != null)
            {
                return await GetStreamImdbMovie(config, imdb[2..]);
            }

            return GetStreamsResult(userId, movies, config.AuthToken);
        }

        var seriesIds = new Dictionary<string, string>();
        if (map.TvdbId is int tvdb)
        {
            seriesIds["Tvdb"] = tvdb.ToString(CultureInfo.InvariantCulture);
        }

        if (map.TmdbTvId is int tmdbTv)
        {
            seriesIds["Tmdb"] = tmdbTv.ToString(CultureInfo.InvariantCulture);
        }

        if (imdb != null)
        {
            seriesIds["Imdb"] = imdb;
        }

        var episodeInSeason = episodeNum.Value + map.EpisodeOffset;
        var episodes = seriesIds.Count == 0 ? [] : FindEpisodes(user, seriesIds, map.Season, episodeInSeason);
        LogBuffer.AddLog($"[Anime] {source}:{animeId} ep {episodeNum} -> S{map.Season?.ToString(CultureInfo.InvariantCulture) ?? "abs"}E{episodeInSeason}: {episodes.Count} match(es)", LogLevel.Info);
        if (episodes.Count == 0 && imdb != null && map.Season is int season && season > 0)
        {
            return await GetStreamImdbTv(config, imdb[2..], season, episodeInSeason);
        }

        return GetStreamsResult(userId, episodes, config.AuthToken);
    }

    /// <summary>
    /// Finds an episode of a series matched by any of the given provider ids. With no season the
    /// episode number is treated as absolute, counted across the regular seasons in order.
    /// </summary>
    private IReadOnlyList<BaseItem> FindEpisodes(Jellyfin.Database.Implementations.Entities.User user, Dictionary<string, string> providerIds, int? season, int episode)
    {
        var series = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Series], HasAnyProviderId = providerIds });
        if (series.Count == 0)
        {
            return [];
        }

        var seriesIds = series.Select(s => s.Id).ToArray();
        if (season != null)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.Episode],
                AncestorIds = seriesIds,
                ParentIndexNumber = season,
                IndexNumber = episode,
            });
        }

        var ordered = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = seriesIds })
            .Where(e => (e.ParentIndexNumber ?? 0) > 0 && e.IndexNumber != null)
            .GroupBy(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value))
            .OrderBy(g => g.Key.Item1)
            .ThenBy(g => g.Key.Item2)
            .ToList();
        return episode >= 1 && episode <= ordered.Count ? ordered[episode - 1].ToList() : [];
    }
}
