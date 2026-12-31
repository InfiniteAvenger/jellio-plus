using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>Seekable read-only wrapper that reports read positions to the <see cref="PlaybackTracker"/>.</summary>
internal sealed class TrackingStream : Stream
{
    private readonly Stream _inner;
    private readonly PlaybackTracker _tracker;
    private readonly PlaybackTarget _target;
    private ReadHandle? _handle;

    public TrackingStream(Stream inner, PlaybackTracker tracker, PlaybackTarget target)
    {
        _inner = inner;
        _tracker = tracker;
        _target = target;
    }

    public override bool CanRead => true;

    public override bool CanSeek => _inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Track(_inner.Read(buffer, offset, count));

    public override int Read(Span<byte> buffer) => Track(_inner.Read(buffer));

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Track(await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Track(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _handle?.End();
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        _handle?.End();
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private int Track(int read)
    {
        if (read > 0)
        {
            _handle ??= _tracker.BeginRead(_target, _inner.Position - read);
            _handle.OnRead(_inner.Position, read);
        }

        return read;
    }
}
