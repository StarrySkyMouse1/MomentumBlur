using System.Globalization;
using Mmod.Core.Models;

namespace Mmod.Core.Services;

/// <summary>
/// Attempt-scoped, reversible game configuration for deterministic replay capture.
/// Optional convars are only overridden after their numeric value is captured.
/// </summary>
public sealed class CaptureConVarScope
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private readonly INetConClient _netCon;
    private readonly Action<string, string> _log;
    private readonly List<CapturedConVar> _captured = [];

    private readonly GameSettingsRecovery? _recovery;

    public CaptureConVarScope(INetConClient netCon, Action<string, string> log, GameSettingsRecovery? recovery = null)
    {
        _netCon = netCon;
        _log = log;
        _recovery = recovery;
    }

    public async Task CaptureOriginalAsync(string name, CancellationToken token)
    {
        if (_captured.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            return;

        var original = await TryReadAsync(name, token);
        if (original is null)
        {
            throw new InvalidOperationException($"无法读取 {name} 原值，已停止录制以保护游戏设置。");
        }

        _recovery?.Remember(name, original.Value, 0);
        _captured.Add(new CapturedConVar(name, original.Value));
        _log("Info", $"录制环境：已记录 {name} 原值 {Format(original.Value)}");
    }

    public async Task ApplyAsync(int hostFramerate, int? foregroundFpsLimit, CancellationToken token)
    {
        await CaptureAndSetRequiredAsync("sv_cheats", 1, 0, token);

        await TryCaptureAndSetAsync("mom_toasts_enable", 0, token);
        await TryCaptureAndSetAsync("mom_hud_endofrun_autoshow", 0, token);
        await TryCaptureAndSetAsync("mom_hud_speedometer_show", 1, token);
        await TryCaptureAndSetAsync("mom_hud_version_info", 0, token);
        await TryCaptureAndSetAsync("cl_showpos", 0, token);
        await TryCaptureAndSetAsync("mat_queue_mode", 0, token);
        await TryCaptureAndSetAsync("engine_no_focus_sleep", 0, token);
        await TryCaptureAndSetAsync("cl_predict", 0, token);
        await TryCaptureAndSetAsync("cl_interp_ratio", 2, token);
        await TryCaptureAndSetAsync("cl_interp", 0.1, token);
        await TryCaptureAndSetAsync("cl_updaterate", 60, token);
        await TryCaptureAndSetAsync("sv_minupdaterate", 60, token);
        await TryCaptureAndSetAsync("sv_maxupdaterate", 60, token);

        if (foregroundFpsLimit is > 0)
        {
            var original = await TryReadAsync("fps_max", token)
                ?? throw new RecordingStageException(RecordingFailureKind.InvalidInput,
                    "无法读取 fps_max 原值，不能设置并恢复录制速率。");
            await SetCapturedAsync("fps_max", original, foregroundFpsLimit.Value, token);
        }

        // This is the required temporal-supersampling contract. Source builds
        // that do not echo the query are restored to the established safe 0.
        await CaptureAndSetRequiredAsync("host_framerate", hostFramerate, 0, token);
    }

    public async Task RestoreAsync()
    {
        if (_captured.Count == 0 || !_netCon.IsConnected)
            return;

        for (var i = _captured.Count - 1; i >= 0; i--)
        {
            var item = _captured[i];
            try
            {
                using var cts = new CancellationTokenSource(CommandTimeout);
                await _netCon.ExecuteAsync($"{item.Name} {Format(item.OriginalValue)}", CommandTimeout, cts.Token);
                _log("Info", $"录制环境：已恢复 {item.Name} {Format(item.OriginalValue)}");
            }
            catch (Exception ex)
            {
                _log("Warning", $"录制环境：恢复 {item.Name} 失败：{ex.Message}");
            }
        }

        _captured.Clear();
    }

    private async Task TryCaptureAndSetAsync(string name, double value, CancellationToken token)
    {
        var original = await TryReadAsync(name, token);
        if (original is null)
        {
            _log("Warning", $"录制环境：无法可靠读取 {name}，未覆盖该变量。");
            return;
        }

        await SetCapturedAsync(name, original.Value, value, token);
    }

    private async Task CaptureAndSetRequiredAsync(string name, double value, double restoreFallback, CancellationToken token)
    {
        var original = await TryReadAsync(name, token);
        if (original is null)
        {
            original = restoreFallback;
            _log("Warning", $"录制环境：无法读取 {name} 原值；结束后恢复安全值 {Format(restoreFallback)}。");
        }

        await SetCapturedAsync(name, original.Value, value, token);
    }

    private async Task<double?> TryReadAsync(string name, CancellationToken token)
    {
        try
        {
            var result = await _netCon.ExecuteStrictAsync(name, CommandTimeout, [], token);
            return MomentumReplaySession.TryReadNumericConVar(result, name, out var value) ? value : null;
        }
        catch (Exception ex)
        {
            _log("Warning", $"录制环境：查询 {name} 失败：{ex.Message}");
            return null;
        }
    }

    private async Task SetCapturedAsync(string name, double originalValue, double value, CancellationToken token)
    {
        _recovery?.Remember(name, originalValue, value);
        _captured.Add(new CapturedConVar(name, originalValue));
        await _netCon.ExecuteAsync($"{name} {Format(value)}", CommandTimeout, token);
        _log("Info", $"录制环境：{name} {Format(value)}（原值 {Format(originalValue)}）");
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private sealed record CapturedConVar(string Name, double OriginalValue);
}
