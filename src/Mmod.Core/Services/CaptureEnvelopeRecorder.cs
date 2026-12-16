using Mmod.Core.Models;

namespace Mmod.Core.Services;

/// <summary>
/// Capture-first envelope driven by positive evidence: startmovie → CaptureReady
/// → watch → PlaybackEvidence anchor → envelope end → strict endmovie → physical
/// TGA quiescence → pipeline finalize. No fixed sleep is treated as proof; every
/// boundary must be positively confirmed or the attempt fails. Cleanup on
/// failure is the caller's responsibility (CaptureCleanupCoordinator).
/// </summary>
public static class CaptureEnvelopeRecorder
{
    public const int CaptureReadyMinFrames = 3;
    public const double PreSafetySeconds = 2.0;
    public const double TailSafetySeconds = 2.5;
    private const long CaptureStartMinimumFreeBytes = 64L * 1024 * 1024;

    /// <summary>Frames after ActivityAnchor: RunTime + PreSafety + TailSafety at capture FPS.</summary>
    public static int ComputeEnvelopeFrameCount(double runTimeSeconds, int supersamplingMultiplier)
    {
        var captureFps = Math.Max(1, supersamplingMultiplier) * ProjectConstants.FinalOutputFramerate;
        var envelopeSeconds = Math.Max(0.1, runTimeSeconds) + PreSafetySeconds + TailSafetySeconds;
        return Math.Max(1, (int)Math.Ceiling(envelopeSeconds * captureFps));
    }

    public static int ComputeSafeEndFrame(int activityAnchorFrame, double runTimeSeconds, int supersamplingMultiplier) =>
        activityAnchorFrame + ComputeEnvelopeFrameCount(runTimeSeconds, supersamplingMultiplier);

    /// <summary>
    /// Full recording envelope for a node attempt. Throws on any unproven
    /// boundary; cleanup is delegated to the caller. Returns the pipeline
    /// finalize result (real counters) for downstream media validation.
    /// </summary>
    public static async Task<PipelineFinalizeResult> RecordAsync(
        INetConClient netCon,
        ICapturePipeline pipeline,
        UserSettings user,
        string gameRelativeReplayPath,
        double runTimeSeconds,
        IGameSessionHealthMonitor? health,
        Action<string>? phase,
        Action<RecordingLogEntry>? structuredLog,
        CancellationToken token,
        RecordingTimeoutPolicy? timeouts = null,
        Action<NodeExecutionStage>? onStage = null,
        Action<DiskHealthSnapshot?, PerformanceSnapshot>? telemetry = null,
        IRamDiskRuntimeGuard? ramDiskGuard = null)
    {
        timeouts ??= RecordingTimeoutPolicy.Default;
        using var guardLinkedCts = ramDiskGuard is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(token, ramDiskGuard.EmergencyToken)
            : null;
        var effectiveToken = guardLinkedCts?.Token ?? token;
        var startedAt = DateTime.UtcNow;
        int? diagnosticSafeEnd = null;
        var lastDiagnosticAt = DateTime.MinValue;

        void Snapshot(string reason, DiskHealthSnapshot? disk = null)
        {
            lastDiagnosticAt = DateTime.UtcNow;
            var watcher = pipeline.Watcher;
            var perf = pipeline.Performance;
            var fed = pipeline.FedCount;
            phase?.Invoke($"CaptureDiagnostics Reason={reason} ElapsedSec={(DateTime.UtcNow - startedAt).TotalSeconds:0.###} " +
                $"Session={pipeline.CaptureSessionId} Prefix={watcher.SequencePrefix} Fed={fed} SafeEnd={diagnosticSafeEnd?.ToString() ?? "-"} " +
                $"RemainingFrames={(diagnosticSafeEnd is { } end ? Math.Max(0, end - fed).ToString() : "-")} " +
                $"Anchor={pipeline.ActivityAnchorFrame} LastVisual={pipeline.LastVisualChangeFrame} " +
                $"MaxObservedIndex={watcher.MaxObservedFrameIndex} LastAcceptedIndex={watcher.LastAcceptedFrameIndex} " +
                $"SessionFiles={watcher.SessionFileCount} Candidate={watcher.CandidateCount} Pending={watcher.PendingCount} " +
                $"LastWriteUtc={watcher.LastPhysicalFileWriteUtc:O} LastStableUtc={watcher.LastStableFrameUtc:O} " +
                $"Produced={perf.ProducedFrames} Consumed={perf.ConsumedFrames} Output={perf.OutputFrames} " +
                $"ProducedFps={perf.ProducedFramesPerSecond:0.###} ConsumedFps={perf.ConsumedFramesPerSecond:0.###} " +
                $"BacklogBytes={perf.Backlog.PendingBytes} Trend={perf.BacklogTrend} PendingReadFailure={watcher.GetBacklogSnapshot().HasReadFailure} " +
                $"QualityBackend={perf.QualityBackend} EncoderBackend={perf.EncoderBackend} " +
                $"DiskState={disk?.State} TotalBytes={disk?.TotalBytes} FreeBytes={disk?.FreeBytes} SafetyBytes={disk?.SafetyBytes}");
            if (watcher is TgaDirectoryWatcher tgaWatcher)
                phase?.Invoke($"CaptureCandidateDiagnostics Reason={reason} {tgaWatcher.DescribeCandidates((int)Math.Min(fed, int.MaxValue))}");
            if (pipeline is TgaPipelineOrchestrator tgaPipeline)
                phase?.Invoke(tgaPipeline.DiagnosticSummary);
        }


        void Stage(NodeExecutionStage stage, string ev, string message, RecordingFailureKind? kind = null)
        {
            onStage?.Invoke(stage);
            var watcher = pipeline.Watcher;
            structuredLog?.Invoke(new RecordingLogEntry(
                TaskId: "?",
                NodeId: null,
                AttemptId: null,
                CaptureSessionId: pipeline.CaptureSessionId,
                Stage: stage,
                Event: ev,
                ElapsedMs: (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
                FedCount: pipeline.FedCount,
                CandidateCount: watcher.CandidateCount,
                PendingCount: watcher.PendingCount,
                LastPhysicalWriteUtc: watcher.LastPhysicalFileWriteUtc,
                GamePid: null,
                FailureKind: kind,
                Message: message));
            Snapshot(ev);
        }

        try
        {
            // 1. Clean baseline: no active startmovie from a previous session.
            Stage(NodeExecutionStage.PreparingCaptureBaseline, "Begin", "开始录制 Envelope");
            ramDiskGuard?.VerifyNow();
            var baselineStop = await MomentumReplaySession.ExecuteEndMovieAsync(netCon, timeouts, phase, effectiveToken);
            if (baselineStop is not StopMovieResult.CommandAcked and not StopMovieResult.KnownAlreadyStopped)
            {
                throw new CaptureStopUnconfirmedException($"准备阶段 endmovie 未确认（{baselineStop}）。");
            }

            // The watch directory is a dedicated RAM capture target. Once the
            // previous writer is positively stopped, remove every residual TGA
            // (including stale prefixes from earlier attempts) before sampling
            // free space and starting the new unique-prefix stream.
            var watchDirectory = WatchDirectoryHelper.ResolveEffectiveWatchDirectory(user, user.GameRootPath);
            var cleanup = WatchDirectoryHelper.ClearResidualTgaFiles(watchDirectory);
            phase?.Invoke(
                $"清理遗留 TGA：{cleanup.DeletedFiles} 个，释放 {ToGiB(cleanup.DeletedBytes):0.00} GiB");

            // Refuse to start only after cleanup has restored all reclaimable
            // capacity. This prevents stale files from causing an immediate
            // DiskPressure stop while preserving the configured safety floor.
            if (health is not null)
            {
                var preflightDisk = health.GetWatchDiskHealth(user.DiskSafetyFreePercent);
                Snapshot("PreflightDisk", preflightDisk);
                if (preflightDisk.State is not DiskSafetyState.Disabled and not DiskSafetyState.Unavailable &&
                    preflightDisk.FreeBytes < CaptureStartMinimumFreeBytes)
                {
                    throw new DiskPressureException(
                        $"清理遗留 TGA 后空间仍不足：监视盘 {FormatDriveRoot(preflightDisk.DriveRoot)} " +
                        $"剩余 {preflightDisk.FreePercent:0.0}% / {ToGiB(preflightDisk.FreeBytes):0.00} GiB，" +
                        $"安全下限 {preflightDisk.SafetyPercent}% / {ToGiB(preflightDisk.SafetyBytes):0.00} GiB。",
                        preflightDisk);
                }

                if (preflightDisk.State == DiskSafetyState.Critical)
                {
                    // Preserve the verified controlled-stop/partial contract
                    // when the RAM disk itself is genuinely too small even
                    // after all stale TGA files have been reclaimed.
                    phase?.Invoke(
                        $"磁盘压力：清理后监视盘 {FormatDriveRoot(preflightDisk.DriveRoot)} " +
                        $"仍只剩 {preflightDisk.FreePercent:0.0}%，CaptureReady 后将受控收尾。");
                }
                else if (preflightDisk.State == DiskSafetyState.Unavailable)
                {
                    phase?.Invoke(
                        $"磁盘采样暂不可用：开始录制前无法读取监视盘 {FormatDriveRoot(preflightDisk.DriveRoot)} 的空间状态。");
                }
                else if (preflightDisk.State == DiskSafetyState.Warning)
                {
                    phase?.Invoke(
                        $"磁盘警告：清理后监视盘 {FormatDriveRoot(preflightDisk.DriveRoot)} " +
                        $"剩余 {preflightDisk.FreePercent:0.0}%（警告线 {preflightDisk.WarningPercent}%）");
                }
            }

            // 2. Start movie with the unique session prefix (strict, failure patterns).
            // Final synchronous RAM-disk & junction proof immediately before startmovie opens any TGA file.
            ramDiskGuard?.VerifyNow();
            Stage(NodeExecutionStage.StartingMovie, "StartMovie", "开始 startmovie");
            try
            {
                var useCaptureSubfolder = WatchDirectoryHelper.UsesCaptureSubfolder(
                    user.GameRootPath,
                    user.RamDiskWatchDirectory ?? string.Empty);
                await MomentumReplaySession.ExecuteStartMovieAsync(
                    netCon,
                    user.MovieSequenceName,
                    timeouts,
                    phase,
                    effectiveToken,
                    useCaptureSubfolder);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                ramDiskGuard?.ThrowIfViolated();
                throw new RecordingStageException(RecordingFailureKind.CaptureStartFailed, ex.Message, ex);
            }

            // 3. CaptureReady evidence: the current session is actually producing TGA.
            Stage(NodeExecutionStage.WaitingCaptureReady, "WaitingCaptureReady", "等待 CaptureReady");
            try
            {
                await pipeline.WaitUntilFedAsync(CaptureReadyMinFrames, timeouts.CaptureReadyTimeout, effectiveToken);
            }
            catch (TimeoutException ex)
            {
                ramDiskGuard?.ThrowIfViolated();
                throw new RecordingStageException(RecordingFailureKind.CaptureStartFailed, ex.Message, ex);
            }
            phase?.Invoke($"WaitingCaptureReady：已确认 {pipeline.FedCount} 帧 TGA");
            pipeline.ResetActivityTracking();

            // 4. Start replay watch (typed result).
            Stage(NodeExecutionStage.StartingReplay, "StartingReplay", "发送 replay watch");
            try
            {
                await MomentumReplaySession.StartWatchAsync(netCon, gameRelativeReplayPath, phase, effectiveToken, timeouts);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                ramDiskGuard?.ThrowIfViolated();
                throw new RecordingStageException(RecordingFailureKind.ReplayRejected, ex.Message, ex);
            }

            // 5. Playback evidence (robust visual probe; no hash-only anchor).
            Stage(NodeExecutionStage.WaitingPlaybackEvidence, "WaitingPlaybackEvidence", "等待播放证据");
            try
            {
                await pipeline.WaitUntilActivityAsync(timeouts.PlaybackEvidenceTimeout, effectiveToken);
            }
            catch (TimeoutException ex)
            {
                ramDiskGuard?.ThrowIfViolated();
                throw new RecordingStageException(RecordingFailureKind.PlaybackEvidenceTimeout, ex.Message, ex);
            }
            var anchor = pipeline.ActivityAnchorFrame
                ?? throw new InvalidOperationException("PlaybackEvidence anchor 未建立。");
            phase?.Invoke($"PlaybackEvidenceConfirmed @ Anchor={anchor}");

            var safeEnd = ComputeSafeEndFrame(anchor, runTimeSeconds, user.SupersamplingMultiplier);
            diagnosticSafeEnd = safeEnd;
            var captureFps = Math.Max(1, user.SupersamplingMultiplier) * ProjectConstants.FinalOutputFramerate;
            var tailFrames = Math.Max(1, (int)Math.Ceiling(TailSafetySeconds * captureFps));
            var tailStart = Math.Max(anchor, safeEnd - tailFrames);
            phase?.Invoke($"Recording：SafeEndFrame={safeEnd}（Anchor={anchor} + RunTime/Pre/Tail；不以画面静止提前结束）");
            Stage(NodeExecutionStage.Capturing, "Capturing", $"目标 SafeEnd={safeEnd}");

            // 6. Capturing loop: race user cancellation / pipeline fault / game exit /
            //    full capture envelope / stage timeout. Visual stillness can occur
            //    during playback and must never shorten the capture envelope. Disk health
            //    is sampled once immediately, then at most once per
            //    DiskHealthSampleInterval (time-throttled, never per frame).
            var lastFed = pipeline.FedCount;
            var lastFedAt = DateTime.UtcNow;
            var lastDiskSampleAt = DateTime.MinValue;
            var consecutiveUnavailableSamples = 0;
            var lastDiskState = (DiskSafetyState?)null;
            DiskHealthSnapshot? pressureSnapshot = null;
            DiskHealthSnapshot? latestDiskSnapshot = null;
            var waitSlotCount = 2 + (health is not null ? 1 : 0) + (ramDiskGuard is not null ? 1 : 0);
            var waitTasks = new Task[waitSlotCount];
            waitTasks[1] = pipeline.Completion;
            var nextWaitSlot = 2;
            if (health is not null)
                waitTasks[nextWaitSlot++] = health.GameExitedTask;
            if (ramDiskGuard is not null)
                waitTasks[nextWaitSlot] = ramDiskGuard.ViolationTask;
            while (pipeline.FedCount < safeEnd)
            {
                ramDiskGuard?.ThrowIfViolated();
                token.ThrowIfCancellationRequested();
                ThrowIfFaulted(pipeline);

                if (health is not null)
                {
                    if (health.GameExitedTask.IsCompleted)
                        throw new GameExitedException("录制中游戏进程退出。");
                    if (DateTime.UtcNow - lastDiskSampleAt >= timeouts.DiskHealthSampleInterval)
                    {
                        lastDiskSampleAt = DateTime.UtcNow;
                        var snapshot = health.GetWatchDiskHealth(user.DiskSafetyFreePercent);
                        latestDiskSnapshot = snapshot;
                        switch (snapshot.State)
                        {
                            case DiskSafetyState.Disabled:
                                consecutiveUnavailableSamples = 0;
                                lastDiskState = null;
                                break;
                            case DiskSafetyState.Normal:
                            case DiskSafetyState.Warning:
                                if (lastDiskState != snapshot.State)
                                {
                                    lastDiskState = snapshot.State;
                                    if (snapshot.State == DiskSafetyState.Warning)
                                        phase?.Invoke($"磁盘警告：监视盘 {FormatDriveRoot(snapshot.DriveRoot)} 剩余 {snapshot.FreePercent:0.0}%（警告线 {snapshot.WarningPercent}%）");
                                }
                                consecutiveUnavailableSamples = 0;
                                break;
                            case DiskSafetyState.Critical:
                                // M4: keep the triggering snapshot, stop waiting
                                // for SafeEnd, and run the controlled stop
                                // (endmovie → quiescence → drain → Finish).
                                pressureSnapshot = snapshot;
                                Snapshot("DiskCriticalBeforeStop", snapshot);
                                phase?.Invoke(
                                    $"磁盘压力 Critical：监视盘 {FormatDriveRoot(snapshot.DriveRoot)} " +
                                    $"剩余 {snapshot.FreePercent:0.0}% / {ToGiB(snapshot.FreeBytes):0.00} GiB，" +
                                    $"Fed={pipeline.FedCount} Candidate={pipeline.Watcher.CandidateCount} " +
                                    $"Pending={pipeline.Watcher.PendingCount} Anchor={pipeline.ActivityAnchorFrame?.ToString() ?? "-"} " +
                                    $"LastVisual={pipeline.LastVisualChangeFrame?.ToString() ?? "-"} " +
                                    $"StaticGap={GetStaticGap(pipeline)} SafeEnd={safeEnd}，进入受控收尾。");
                                break;
                            case DiskSafetyState.Unavailable:
                                consecutiveUnavailableSamples++;
                                if (consecutiveUnavailableSamples >= timeouts.DiskHealthUnavailableMaxConsecutiveSamples)
                                {
                                    throw new DiskHealthUnavailableException(
                                        $"监视盘 {FormatDriveRoot(snapshot.DriveRoot)} 健康采样连续 {consecutiveUnavailableSamples} 次不可用，无法确认磁盘空间安全。",
                                        snapshot);
                                }
                                phase?.Invoke($"磁盘采样不可用（{consecutiveUnavailableSamples}/{timeouts.DiskHealthUnavailableMaxConsecutiveSamples}）：{FormatDriveRoot(snapshot.DriveRoot)}");
                                break;
                        }
                    }
                }

                if (pressureSnapshot is not null)
                    break; // controlled stop; do not keep waiting for SafeEnd

                if (pipeline.FedCount != lastFed)
                {
                    lastFed = pipeline.FedCount;
                    lastFedAt = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastFedAt > timeouts.NoPhysicalTgaProgressTimeout)
                {
                    throw new RecordingStageException(
                        RecordingFailureKind.TgaWriteStalled,
                        "TGA 帧连续无增长（Recording Stall）。");
                }

                phase?.Invoke(pipeline.FedCount >= tailStart
                    ? $"Recording：尾帧收集 {pipeline.FedCount}/{safeEnd}"
                    : $"Recording：{pipeline.FedCount}/{safeEnd}");
                telemetry?.Invoke(latestDiskSnapshot, pipeline.Performance);
                if (DateTime.UtcNow - lastDiagnosticAt >= TimeSpan.FromSeconds(5))
                    Snapshot(pipeline.FedCount >= tailStart ? "TailHeartbeat" : "Heartbeat", latestDiskSnapshot);
                waitTasks[0] = Task.Delay(timeouts.ProgressSampleInterval, effectiveToken);
                await Task.WhenAny(waitTasks);
                // Immediate exit when the RAM disk guard tripped, pipeline faulted,
                // or the game exited — do not wait for the next tick.
                ramDiskGuard?.ThrowIfViolated();
                ThrowIfFaulted(pipeline);
                if (health?.GameExitedTask.IsCompleted == true)
                    throw new GameExitedException("录制中游戏进程退出。");
            }

            // 6b. DiskPressure Critical: controlled stop, never a skip of the
            //     finalization. Order: strict endmovie → physical quiescence →
            //     freeze/drain → Native Finish. Any failure propagates without
            //     a controlled-stop result, so no partial can be recorded.
            if (pressureSnapshot is not null)
            {
                Stage(NodeExecutionStage.DiskPressureRequested, "DiskPressureControlledStop", "磁盘压力受控收尾");
                var pressureStop = await MomentumReplaySession.ExecuteEndMovieAsync(netCon, timeouts, phase, effectiveToken);
                if (pressureStop is not StopMovieResult.CommandAcked and not StopMovieResult.KnownAlreadyStopped)
                {
                    ramDiskGuard?.ThrowIfViolated();
                    if (pressureStop == StopMovieResult.NetConLost)
                        throw new CaptureStopUnconfirmedException("DiskPressure 受控收尾：endmovie NetCon 断开，无法确认停止。");
                    throw new CaptureStopUnconfirmedException($"DiskPressure 受控收尾：endmovie 未确认（{pressureStop}）。");
                }

                Stage(NodeExecutionStage.WaitingCaptureQuiescence, "DiskPressureQuiescence", "等待 TGA 物理静默");
                await WaitForQuiescenceAsync(pipeline, timeouts, effectiveToken);

                // FinalizeAsync performs freeze → drain → native Finish; advance
                // the state machine through the same stages so no transition is
                // skipped.
                Stage(NodeExecutionStage.FreezingWatcher, "DiskPressureFreeze", "冻结 watcher");
                Stage(NodeExecutionStage.DrainingFrames, "DiskPressureDrain", "排空已稳定帧");
                Stage(NodeExecutionStage.FinalizingEncoder, "DiskPressureFinalize", "Native Finish");
                var finalize = await pipeline.FinalizeAsync(timeouts, effectiveToken);
                Snapshot("DiskPressureFinalized", health?.GetWatchDiskHealth(user.DiskSafetyFreePercent));

                if (pipeline.ActivityAnchorFrame is null || !pipeline.HasVisualChange)
                    throw new InvalidOperationException("成片校验失败：DiskPressure 收尾前未建立 PlaybackEvidence。");

                // Critical interrupted the capture envelope. Preserve the media
                // as a partial even if draining adds more frames. Total MP4
                // duration includes pre-roll, and visual stillness is not proof
                // that the replay reached its end. Neither can promote a stop
                // caused by disk pressure to a successful full recording.
                var outputDurationSeconds = finalize.ProducedFrames / (double)ProjectConstants.FinalOutputFramerate;
                phase?.Invoke(
                    $"DiskPressureIncomplete：Submitted={finalize.SubmittedFrames} SafeEnd={safeEnd} " +
                    $"Output={finalize.ProducedFrames} OutputDuration={outputDurationSeconds:0.###}s " +
                    $"ReplayDuration={runTimeSeconds:0.###}s " +
                    $"Anchor={pipeline.ActivityAnchorFrame?.ToString() ?? "-"} " +
                    $"LastVisual={pipeline.LastVisualChangeFrame?.ToString() ?? "-"} " +
                    $"StaticGap={GetStaticGap(pipeline)}；磁盘保护中断，保留 partial，不作为完整阶段合并。");

                var stopResult = new ControlledStopResult(
                    Finalize: finalize,
                    Snapshot: pressureSnapshot,
                    LastFrameIndex: finalize.LastFrameIndex,
                    SubmittedFrames: finalize.SubmittedFrames,
                    OutputFrames: finalize.ProducedFrames,
                    StoppedAtUtc: DateTimeOffset.UtcNow);
                Stage(NodeExecutionStage.ControlledStopFinalized, "DiskPressureControlledStopFinalized", "受控收尾与 Native finalize 完成，等待 partial 校验与提交");
                throw new DiskPressureException(
                    $"监视盘 {FormatDriveRoot(pressureSnapshot.DriveRoot)} 剩余 {pressureSnapshot.FreePercent:0.0}% / {ToGiB(pressureSnapshot.FreeBytes):0.0} GiB，" +
                    $"已达到安全下限 {pressureSnapshot.SafetyPercent}% / {ToGiB(pressureSnapshot.SafetyBytes):0.0} GiB。" +
                    $"已受控收尾但完整性证据不足（帧 {finalize.SubmittedFrames}，输出 {finalize.ProducedFrames}，" +
                    $"输出时长 {outputDurationSeconds:0.###}s，回放 {runTimeSeconds:0.###}s，" +
                    $"完整目标帧 {safeEnd}）。请降低前台 TGA 生成速率上限或增加监视盘容量后重录此节点。",
                    pressureSnapshot,
                    stopResult);
            }

            phase?.Invoke($"CaptureEnvelopeReached：Fed={pipeline.FedCount} SafeEnd={safeEnd}；完整包络与安全尾帧已收集。");

            // 7. Strict endmovie: only CommandAcked / KnownAlreadyStopped proceed.
            Stage(NodeExecutionStage.RequestingMovieStop, "EndMovie", "请求停止录制");
            var stop = await MomentumReplaySession.ExecuteEndMovieAsync(netCon, timeouts, phase, effectiveToken);
            if (stop is not StopMovieResult.CommandAcked and not StopMovieResult.KnownAlreadyStopped)
            {
                ramDiskGuard?.ThrowIfViolated();
                if (stop == StopMovieResult.NetConLost)
                    throw new CaptureStopUnconfirmedException("endmovie：NetCon 已断开，无法确认停止。");
                throw new CaptureStopUnconfirmedException($"endmovie 未确认（{stop}）。");
            }

            // 8. Physical TGA quiescence: proof the writer actually stopped.
            Stage(NodeExecutionStage.WaitingCaptureQuiescence, "Quiescence", "等待 TGA 物理静默");
            await WaitForQuiescenceAsync(pipeline, timeouts, effectiveToken);

            // 9. FinalizeAsync performs freeze → drain → native Finish. Keep
            // the persisted state machine aligned with those real boundaries;
            // otherwise a successful capture is rejected as the illegal jump
            // WaitingCaptureQuiescence → FinalizingEncoder.
            Stage(NodeExecutionStage.FreezingWatcher, "Freeze", "冻结 watcher");
            Stage(NodeExecutionStage.DrainingFrames, "Drain", "排空已稳定帧");
            Stage(NodeExecutionStage.FinalizingEncoder, "Finalize", "Native Finish");
            var result = await pipeline.FinalizeAsync(timeouts, effectiveToken);
            Snapshot("Finalized", health?.GetWatchDiskHealth(user.DiskSafetyFreePercent));

            // 10. Playback evidence must have survived end-to-end.
            if (pipeline.ActivityAnchorFrame is null || !pipeline.HasVisualChange)
                throw new InvalidOperationException("成片校验失败：录制过程中未建立 PlaybackEvidence。");

            // Do not mark the attempt Completed here. The coordinator still
            // has to positively validate the media and atomically commit it:
            // FinalizingEncoder → ValidatingClip → CommittingClip → Completed.
            phase?.Invoke($"FinalizeCompleted：Fed={result.SubmittedFrames} Out={result.ProducedFrames} 输出={result.OutputPath}");
            return result;
        }
        catch (OperationCanceledException)
        {
            if (ramDiskGuard?.Violation is { } violation)
            {
                Snapshot("RamDiskSafetyViolation");
                Stage(NodeExecutionStage.CleaningUp, "RamDiskSafetyViolation", violation.Message, RecordingFailureKind.RamDiskSafetyViolation);
                throw violation;
            }
            Snapshot(token.IsCancellationRequested ? "UserCancellation" : "UnexpectedCancellation");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ramDiskGuard?.Violation is { } violation && ex is not RamDiskSafetyViolationException)
            {
                Snapshot("RamDiskSafetyViolation");
                Stage(NodeExecutionStage.CleaningUp, "RamDiskSafetyViolation", violation.Message, RecordingFailureKind.RamDiskSafetyViolation);
                throw violation;
            }
            Stage(NodeExecutionStage.CleaningUp, "Failure", ex.Message, RecordingFailureClassifier.Classify(ex));
            throw;
        }
    }

    private static void ThrowIfFaulted(ICapturePipeline pipeline)
    {
        if (pipeline.IsFaulted)
            throw new PipelineFaultException(pipeline.Fault?.Message ?? "pipeline fault", pipeline.Fault ?? new Exception("unknown"));
    }

    private static async Task WaitForQuiescenceAsync(
        ICapturePipeline pipeline,
        RecordingTimeoutPolicy timeouts,
        CancellationToken token)
    {
        try
        {
            await pipeline.Watcher.WaitForQuiescenceAsync(
                timeouts.TgaQuiescenceQuietWindow,
                timeouts.TgaQuiescenceHardTimeout,
                token);
        }
        catch (TimeoutException ex)
        {
            throw new RecordingStageException(
                RecordingFailureKind.TgaQuiescenceTimeout,
                ex.Message,
                ex);
        }
    }

    private static double ToGiB(long bytes) => bytes / 1024d / 1024d / 1024d;

    private static long GetStaticGap(ICapturePipeline pipeline) =>
        pipeline.LastVisualChangeFrame is { } lastVisualChange
            ? Math.Max(0, pipeline.FedCount - lastVisualChange)
            : -1;

    private static string FormatDriveRoot(string driveRoot) =>
        string.IsNullOrWhiteSpace(driveRoot) ? "(未知)" : driveRoot;
}
