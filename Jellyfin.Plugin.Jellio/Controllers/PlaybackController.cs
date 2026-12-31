using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Jellio.Helpers;
using Jellyfin.Plugin.Jellio.Models;
using Jellyfin.Plugin.Jellio.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;

namespace Jellyfin.Plugin.Jellio.Controllers;

/// <summary>
/// Serves original media files to Stremio so Jellio can see playback and report it to Jellyfin.
/// </summary>
[ApiController]
[ConfigAuthorize]
[Route("jellio/{config}")]
public class PlaybackController : ControllerBase
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypes();

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly PlaybackTracker _tracker;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackController"/> class.
    /// </summary>
    /// <param name="userManager">Jellyfin user manager.</param>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="mediaSourceManager">Jellyfin media source manager.</param>
    /// <param name="tracker">Playback tracker.</param>
    public PlaybackController(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        PlaybackTracker tracker)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _tracker = tracker;
    }

    /// <summary>
    /// Streams the original file of a media source with range support.
    /// </summary>
    /// <param name="config">Addon configuration from the URL.</param>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="mediaSourceId">Media source id.</param>
    /// <param name="fileName">File name, only there so players can infer the container.</param>
    /// <returns>The file.</returns>
    [HttpGet("play/{itemId:guid}/{mediaSourceId}/{fileName}")]
    [HttpHead("play/{itemId:guid}/{mediaSourceId}/{fileName}")]
    public IActionResult Play(
        [ConfigFromBase64Json] ConfigModel config,
        Guid itemId,
        string mediaSourceId,
        string fileName)
    {
        var userId = (Guid)HttpContext.Items["JellioUserId"]!;
        var user = _userManager.GetUserById(userId);
        var item = user == null ? null : _libraryManager.GetItemById<BaseItem>(itemId, userId);
        if (user == null || item == null)
        {
            return NotFound();
        }

        var source = _mediaSourceManager
            .GetStaticMediaSources(item, false, user)
            .FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
        if (source?.Path == null || source.Protocol != MediaProtocol.File || !System.IO.File.Exists(source.Path))
        {
            LogBuffer.AddLog($"[Playback] No local file for {item.Name} ({mediaSourceId})", LogLevel.Warning);
            return NotFound();
        }

        if (!ContentTypes.TryGetContentType(source.Path, out var contentType))
        {
            contentType = "application/octet-stream";
        }

        Stream body = new FileStream(
            source.Path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (HttpMethods.IsGet(Request.Method))
        {
            var target = new PlaybackTarget(
                userId,
                item.Id,
                item.Name,
                source.Id,
                body.Length,
                source.RunTimeTicks ?? item.RunTimeTicks ?? 0,
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            body = new TrackingStream(body, _tracker, target);
        }

        return File(body, contentType, enableRangeProcessing: true);
    }

    private static FileExtensionContentTypeProvider CreateContentTypes()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".mkv"] = "video/x-matroska";
        provider.Mappings[".m2ts"] = "video/mp2t";
        provider.Mappings[".ts"] = "video/mp2t";
        provider.Mappings[".webm"] = "video/webm";
        return provider;
    }
}
