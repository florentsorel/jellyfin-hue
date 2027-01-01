using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Hue.Services;

/// <summary>
/// Hosted service listening to Jellyfin playback events from <see cref="ISessionManager"/>.
/// </summary>
public class PlaybackListener : IHostedService, IDisposable
{
    private readonly ISessionManager _sessionManager;
    private readonly HueOrchestrator _orchestrator;
    private readonly ILogger<PlaybackListener> _logger;

    // Track pause state per session ID to avoid redundant trigger storms during progress reports
    private readonly ConcurrentDictionary<string, bool> _sessionPauseStates = new(StringComparer.OrdinalIgnoreCase);

    // Serialize playback actions in event order so concurrent handlers cannot interleave light updates
    private readonly object _actionQueueLock = new();
    private Task _actionQueueTail = Task.CompletedTask;

    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackListener"/> class.
    /// </summary>
    /// <param name="sessionManager">The session manager instance.</param>
    /// <param name="orchestrator">The Hue orchestrator instance.</param>
    /// <param name="logger">The logger instance.</param>
    public PlaybackListener(ISessionManager sessionManager, HueOrchestrator orchestrator, ILogger<PlaybackListener> logger)
    {
        _sessionManager = sessionManager;
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Philips Hue playback listener started, subscribing to playback events.");
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Philips Hue playback listener stopping, unsubscribing from events.");
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _sessionPauseStates.Clear();
        return Task.CompletedTask;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Session != null)
        {
            _sessionPauseStates[e.Session.Id] = false;
        }

        EnqueueAction(
            () => _orchestrator.HandlePlayAsync(e.Session, e.Item),
            "playback start");
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Session == null)
        {
            return;
        }

        var isPaused = e.IsPaused;
        var hasPrevious = _sessionPauseStates.TryGetValue(e.Session.Id, out var prevPaused);

        // Only trigger when state actually toggled (play <-> pause) for a session that is still tracked,
        // so late progress reports arriving after PlaybackStopped are ignored
        if (hasPrevious && prevPaused != isPaused)
        {
            _sessionPauseStates[e.Session.Id] = isPaused;

            EnqueueAction(
                () => isPaused
                    ? _orchestrator.HandlePauseAsync(e.Session, e.Item)
                    : _orchestrator.HandleResumeAsync(e.Session, e.Item),
                "playback progress pause/resume");
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Session != null)
        {
            _sessionPauseStates.TryRemove(e.Session.Id, out _);
        }

        EnqueueAction(
            () => _orchestrator.HandleStopAsync(e.Session, e.Item),
            "playback stopped");
    }

    private void EnqueueAction(Func<Task> action, string eventName)
    {
        lock (_actionQueueLock)
        {
            _actionQueueTail = _actionQueueTail.ContinueWith(
                async _ =>
                {
                    try
                    {
                        await action().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Error handling {EventName} event", eventName);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Protected dispose pattern.
    /// </summary>
    /// <param name="disposing">Whether managed resources are disposing.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _sessionManager.PlaybackStart -= OnPlaybackStart;
                _sessionManager.PlaybackProgress -= OnPlaybackProgress;
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
                _sessionPauseStates.Clear();
            }

            _disposed = true;
        }
    }
}
