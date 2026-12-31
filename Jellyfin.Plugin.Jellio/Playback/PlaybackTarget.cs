using System;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>What a stream request plays and for whom.</summary>
/// <param name="UserId">Jellyfin user from the addon config.</param>
/// <param name="ItemId">Jellyfin item being played.</param>
/// <param name="ItemName">Item name for logs.</param>
/// <param name="MediaSourceId">Media source being played.</param>
/// <param name="FileSize">File size in bytes.</param>
/// <param name="RunTimeTicks">Item runtime in ticks.</param>
/// <param name="RemoteAddress">Client address, used to tell devices apart.</param>
internal sealed record PlaybackTarget(
    Guid UserId,
    Guid ItemId,
    string ItemName,
    string MediaSourceId,
    long FileSize,
    long RunTimeTicks,
    string RemoteAddress);
