using System;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>One HTTP request reading the file; promotes itself to the main read after enough bytes.</summary>
internal sealed class ReadHandle
{
    private readonly PlaybackTracker _tracker;
    private readonly long _startOffset;
    private long _bytesRead;
    private int _ended;

    public ReadHandle(PlaybackTracker tracker, PlaybackSession session, long startOffset)
    {
        _tracker = tracker;
        Session = session;
        _startOffset = startOffset;
    }

    public PlaybackSession Session { get; }

    public void OnRead(long newPosition, int count)
    {
        _bytesRead += count;
        if (_bytesRead >= PlaybackTracker.MainReadThresholdBytes)
        {
            _tracker.OnMainRead(Session, Math.Max(newPosition, _startOffset));
        }
    }

    public void End()
    {
        if (System.Threading.Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _tracker.EndRead(Session);
        }
    }
}
