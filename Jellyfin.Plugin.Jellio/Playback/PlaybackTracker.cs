using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellio.Helpers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Jellio.Playback;

/// <summary>
/// Turns file reads served by <see cref="Controllers.PlaybackController"/> into Jellyfin
/// playback start, progress and stop reports, so Stremio plays update resume points,
/// played state and anything listening to Jellyfin playback events (e.g. the Trakt plugin).
/// </summary>
public sealed class PlaybackTracker : IHostedService, IDisposable
{
    /// <summary>A request must read this much before its offset counts as the playback position.</summary>
    internal const long MainReadThresholdBytes = 4L * 1024 * 1024;

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopAfterIdle = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StopAfterStalled = TimeSpan.FromHours(3);
    private static readonly long ReadAheadTicks = TimeSpan.FromSeconds(30).Ticks;

    private readonly ConcurrentDictionary<string, PlaybackSession> _sessions = new();
    private readonly ISessionManager _sessionManager;
    private readonly IUserManager _userManager;
    private Timer? _timer;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackTracker"/> class.
    /// </summary>
    /// <param name="sessionManager">Jellyfin session manager.</param>
    /// <param name="userManager">Jellyfin user manager.</param>
    public PlaybackTracker(ISessionManager sessionManager, IUserManager userManager)
    {
        _sessionManager = sessionManager;
        _userManager = userManager;
    }

    /// <summary>
    /// Registers a new read of a media file and returns a handle the stream reports progress to.
    /// </summary>
    /// <param name="target">What is being played and by whom.</param>
    /// <param name="startOffset">Byte offset the request starts reading at.</param>
    /// <returns>The request handle.</returns>
    internal ReadHandle BeginRead(PlaybackTarget target, long startOffset)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{target.UserId:N}:{target.ItemId:N}:{target.RemoteAddress}");
        var session = _sessions.GetOrAdd(key, _ => new PlaybackSession(key, target));
        lock (session)
        {
            session.ActiveReads++;
            session.LastActivityUtc = DateTime.UtcNow;
        }

        return new ReadHandle(this, session, startOffset);
    }

    /// <summary>Called by a handle once it has read enough to define the playback position.</summary>
    /// <param name="session">The playback session.</param>
    /// <param name="position">Current byte offset of the main read.</param>
    internal void OnMainRead(PlaybackSession session, long position)
    {
        bool reportStart;
        lock (session)
        {
            session.PositionBytes = position;
            session.LastActivityUtc = DateTime.UtcNow;
            reportStart = !session.StartRequested;
            session.StartRequested = true;
        }

        if (reportStart)
        {
            _ = Task.Run(() => ReportStartAsync(session));
        }
    }

    /// <summary>Called when a request finishes or the client disconnects.</summary>
    /// <param name="session">The playback session.</param>
    internal void EndRead(PlaybackSession session)
    {
        lock (session)
        {
            session.ActiveReads = Math.Max(0, session.ActiveReads - 1);
            session.LastActivityUtc = DateTime.UtcNow;
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = TickAsync(), null, TickInterval, TickInterval);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        foreach (var session in _sessions.Values)
        {
            await ReportStopAsync(session).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
    }

    private async Task TickAsync()
    {
        var now = DateTime.UtcNow;
        foreach (var session in _sessions.Values)
        {
            bool stop;
            bool progress;
            lock (session)
            {
                var idle = now - session.LastActivityUtc;
                stop = (session.ActiveReads == 0 && idle > StopAfterIdle) || idle > StopAfterStalled;
                progress = !stop && session.JellyfinSessionId != null;
            }

            try
            {
                if (stop)
                {
                    _sessions.TryRemove(session.Key, out _);
                    await ReportStopAsync(session).ConfigureAwait(false);
                }
                else if (progress)
                {
                    await ReportProgressAsync(session).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LogBuffer.AddLog($"[Playback] Report failed for {session.Target.ItemName}: {ex.Message}", LogLevel.Warning);
            }
        }
    }

    private async Task<string?> EnsureJellyfinSessionAsync(PlaybackSession session)
    {
        var user = _userManager.GetUserById(session.Target.UserId);
        if (user == null)
        {
            return null;
        }

        var deviceId = string.Create(CultureInfo.InvariantCulture, $"jellio-{session.Target.UserId:N}-{session.Target.RemoteAddress}");
        var info = await _sessionManager.LogSessionActivity(
            "Jellio",
            Plugin.Instance?.Version.ToString() ?? "unknown",
            deviceId,
            "Stremio (Jellio)",
            session.Target.RemoteAddress,
            user).ConfigureAwait(false);
        lock (session)
        {
            session.JellyfinSessionId = info.Id;
        }

        return info.Id;
    }

    private async Task ReportStartAsync(PlaybackSession session)
    {
        try
        {
            var sessionId = await EnsureJellyfinSessionAsync(session).ConfigureAwait(false);
            if (sessionId == null)
            {
                return;
            }

            await _sessionManager.OnPlaybackStart(new PlaybackStartInfo
            {
                ItemId = session.Target.ItemId,
                MediaSourceId = session.Target.MediaSourceId,
                SessionId = sessionId,
                PlaySessionId = session.PlaySessionId,
                PositionTicks = EstimatePositionTicks(session),
                PlayMethod = PlayMethod.DirectPlay,
                CanSeek = true,
            }).ConfigureAwait(false);
            LogBuffer.AddLog($"[Playback] Started {session.Target.ItemName} for {session.Target.RemoteAddress}", LogLevel.Info);
        }
        catch (Exception ex)
        {
            LogBuffer.AddLog($"[Playback] Start report failed for {session.Target.ItemName}: {ex.Message}", LogLevel.Warning);
        }
    }

    private async Task ReportProgressAsync(PlaybackSession session)
    {
        var sessionId = await EnsureJellyfinSessionAsync(session).ConfigureAwait(false);
        if (sessionId == null)
        {
            return;
        }

        await _sessionManager.OnPlaybackProgress(new PlaybackProgressInfo
        {
            ItemId = session.Target.ItemId,
            MediaSourceId = session.Target.MediaSourceId,
            SessionId = sessionId,
            PlaySessionId = session.PlaySessionId,
            PositionTicks = EstimatePositionTicks(session),
            PlayMethod = PlayMethod.DirectPlay,
            CanSeek = true,
        }).ConfigureAwait(false);
    }

    private async Task ReportStopAsync(PlaybackSession session)
    {
        string? sessionId;
        lock (session)
        {
            sessionId = session.JellyfinSessionId;
        }

        if (sessionId == null)
        {
            return;
        }

        var position = EstimatePositionTicks(session);
        await _sessionManager.OnPlaybackStopped(new PlaybackStopInfo
        {
            ItemId = session.Target.ItemId,
            MediaSourceId = session.Target.MediaSourceId,
            SessionId = sessionId,
            PlaySessionId = session.PlaySessionId,
            PositionTicks = position,
        }).ConfigureAwait(false);
        var pct = session.Target.RunTimeTicks > 0 ? position * 100 / session.Target.RunTimeTicks : 0;
        LogBuffer.AddLog($"[Playback] Stopped {session.Target.ItemName} at {TimeSpan.FromTicks(position):hh\\:mm\\:ss} ({pct}%)", LogLevel.Info);
    }

    private static long EstimatePositionTicks(PlaybackSession session)
    {
        long bytes;
        lock (session)
        {
            bytes = session.PositionBytes;
        }

        var runtime = session.Target.RunTimeTicks;
        var size = session.Target.FileSize;
        if (runtime <= 0 || size <= 0)
        {
            return 0;
        }

        var fraction = Math.Clamp((double)bytes / size, 0, 1);
        if (fraction >= 0.99)
        {
            return runtime;
        }

        var ticks = (long)(fraction * runtime) - ReadAheadTicks;
        return Math.Clamp(ticks, 0, runtime);
    }
}
