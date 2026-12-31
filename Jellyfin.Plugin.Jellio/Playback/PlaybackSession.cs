using System;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>Mutable state of one item being played on one device. Guarded by locking the instance.</summary>
internal sealed class PlaybackSession
{
    public PlaybackSession(string key, PlaybackTarget target)
    {
        Key = key;
        Target = target;
        PlaySessionId = Guid.NewGuid().ToString("N");
        LastActivityUtc = DateTime.UtcNow;
    }

    public string Key { get; }

    public PlaybackTarget Target { get; }

    public string PlaySessionId { get; }

    public int ActiveReads { get; set; }

    public long PositionBytes { get; set; }

    public DateTime LastActivityUtc { get; set; }

    public bool StartRequested { get; set; }

    public string? JellyfinSessionId { get; set; }
}
