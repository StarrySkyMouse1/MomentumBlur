namespace Mmod.Core.Services;

using Mmod.Core.Models;

/// <summary>
/// The single cleanup orchestrator for the recording chain (plan §6 / P0-09).
/// Every failure/cancel path runs through here with an independent bounded
/// cleanup token; the user's cancellation token never gates cleanup. Cleanup
/// failure never overrides the primary error but is recorded as secondary.
/// </summary>
public sealed class CaptureCleanupCoordinator
{
    private readonly RecordingTimeoutPolicy _timeouts;

    public CaptureCleanupCoordinator(RecordingTimeoutPolicy? timeouts = null)
    {
        _timeouts = timeouts ?? RecordingTimeoutPolicy.Default;
    }

    /// <summary>
    /// Order: strict endmovie → TGA physical quiescence → pipeline finalize
    /// (drain + native finish). Returns whether the capture environment is
    /// provably clean or must be rebuilt.
    /// </summary>
    public async Task<CaptureCleanupResult> CleanupAsync(
        ICapturePipeline? pipeline,
        MomentumProcessController? game,
        CleanupReason reason,
        CancellationToken cleanupToken)
    {
        var secondary = new List<string>();

        // 1. Strict endmovie (only when the game console is still reachable).
        var movieStopConfirmed = game is null || !game.NetCon.IsConnected;
        if (game is not null && game.NetCon.IsConnected)
        {
            try
            {
                var stop = await MomentumReplaySession.ExecuteEndMovieAsync(game.NetCon, _timeouts, null, cleanupToken);
                movieStopConfirmed = stop is StopMovieResult.CommandAcked or StopMovieResult.KnownAlreadyStopped;
                if (!movieStopConfirmed)
                    secondary.Add($"endmovie cleanup 未确认（{stop}）。");
            }
            catch (Exception ex)
            {
                movieStopConfirmed = false;
                secondary.Add($"endmovie cleanup 异常：{ex.Message}");
            }
        }

        // 2. Physical TGA quiescence.
        var tgaQuiescent = pipeline is null || pipeline.State is PipelineState.Finalized or PipelineState.Disposed;
        if (!tgaQuiescent && pipeline is not null)
        {
            try
            {
                await pipeline.Watcher.WaitForQuiescenceAsync(
                    _timeouts.TgaQuiescenceQuietWindow,
                    _timeouts.TgaQuiescenceHardTimeout,
                    cleanupToken);
                tgaQuiescent = true;
            }
            catch (Exception ex)
            {
                secondary.Add($"quiescence cleanup 异常：{ex.Message}");
            }
        }

        // 3. Pipeline finalize (drain + native finish) so no encoder is leaked.
        //    Idempotent by design: a pipeline that already completed its
        //    controlled finalize (M4 DiskPressure path or the happy path) is
        //    in Finalized/Faulted/Disposed state and is never finished twice —
        //    a second native Finish must not corrupt the validated partial.
        var pipelineFinalized = pipeline is null
            || pipeline.State is PipelineState.Finalized or PipelineState.Faulted or PipelineState.Disposed;
        var watcherDrained = pipelineFinalized;
        if (!pipelineFinalized && pipeline is not null)
        {
            if (reason is CleanupReason.Failed or CleanupReason.UserCanceled
                && tgaQuiescent
                && pipeline.FedCount == 0
                && pipeline.Watcher.PendingCount == 0
                && pipeline.Watcher.CandidateCount == 0
                && !pipeline.Watcher.HasUnstableFiles)
            {
                // No frames were ever produced or encoded; freeze watcher and let DisposeAsync tear down cleanly.
                pipeline.Watcher.Freeze();
                pipelineFinalized = true;
                watcherDrained = true;
            }
            else
            {
                try
                {
                    await pipeline.FinalizeAsync(_timeouts, cleanupToken);
                    pipelineFinalized = true;
                    watcherDrained = true;
                }
                catch (Exception ex)
                {
                    secondary.Add($"pipeline finalize cleanup 异常：{ex.Message}");
                }
            }
        }

        var gameHealthy = game is null || game.IsGameRunning;
        var requiresRestart = !movieStopConfirmed || !tgaQuiescent || !pipelineFinalized || !gameHealthy;
        var cleanupState = requiresRestart ? CaptureCleanupState.Dirty : CaptureCleanupState.Clean;
        if (requiresRestart && game is not null && game.OwnsProcess)
            cleanupState = CaptureCleanupState.GameRestartRequired;

        return new CaptureCleanupResult(
            movieStopConfirmed,
            tgaQuiescent,
            watcherDrained,
            pipelineFinalized,
            gameHealthy,
            requiresRestart,
            cleanupState,
            secondary);
    }

    /// <summary>
    /// Fast emergency abort cleanup when the RAM disk disappeared, the junction
    /// broke, or TGA writes landed on physical disk I/O. Stops game writes
    /// immediately (fast endmovie; kills owned process if needed) and skips
    /// waiting on a vanished/unsafe watch directory so we never hang for 30s.
    /// </summary>
    public async Task<CaptureCleanupResult> EmergencyAbortCleanupAsync(
        ICapturePipeline? pipeline,
        MomentumProcessController? game,
        CancellationToken cleanupToken)
    {
        var secondary = new List<string>();
        var movieStopConfirmed = game is null || !game.IsGameRunning;

        if (game is not null && game.IsGameRunning)
        {
            if (game.NetCon.IsConnected)
            {
                try
                {
                    using var fastEndCts = CancellationTokenSource.CreateLinkedTokenSource(cleanupToken);
                    fastEndCts.CancelAfter(TimeSpan.FromSeconds(2));
                    var fastTimeouts = new RecordingTimeoutPolicy
                    {
                        StopMovieTimeout = TimeSpan.FromSeconds(2),
                    };
                    var stop = await MomentumReplaySession.ExecuteEndMovieAsync(game.NetCon, fastTimeouts, null, fastEndCts.Token);
                    movieStopConfirmed = stop is StopMovieResult.CommandAcked or StopMovieResult.KnownAlreadyStopped;
                    if (!movieStopConfirmed)
                        secondary.Add($"紧急中断 endmovie 未确认（{stop}）。");
                }
                catch (Exception ex)
                {
                    movieStopConfirmed = false;
                    secondary.Add($"紧急中断 endmovie 异常：{ex.Message}");
                }
            }

            // If we own the process and either endmovie wasn't confirmed or we're aborting
            // due to RAM-disk/physical-IO violation, terminate the process immediately to
            // guarantee zero further disk writes.
            if (game.OwnsProcess && game.Process is { HasExited: false } proc)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    movieStopConfirmed = true;
                }
                catch (Exception ex)
                {
                    secondary.Add($"紧急终止游戏进程失败：{ex.Message}");
                }
            }
        }

        if (pipeline is not null)
        {
            try { pipeline.Watcher.Freeze(); } catch { }
        }

        var cleanupState = game is not null && game.OwnsProcess
            ? CaptureCleanupState.GameRestartRequired
            : CaptureCleanupState.Dirty;

        return new CaptureCleanupResult(
            MovieStopConfirmed: movieStopConfirmed,
            TgaQuiescent: false,
            WatcherDrained: false,
            PipelineFinalized: false,
            GameStillHealthy: false,
            RequiresGameRestart: true,
            CleanupState: cleanupState,
            SecondaryErrors: secondary);
    }
}
