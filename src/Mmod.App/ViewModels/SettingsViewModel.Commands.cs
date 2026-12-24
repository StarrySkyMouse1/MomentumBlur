using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mmod.Core.Models;
using Mmod.Core.Services;
using System.IO;

namespace Mmod.App.ViewModels;

public sealed record GameCommandRow(string Command, string Saved, string History, string Detail);

public partial class SettingsViewModel
{
    [ObservableProperty] private bool commandsExpanded;
    [ObservableProperty] private string commandSummary = string.Empty;
    [ObservableProperty] private IReadOnlyList<GameCommandRow> gameCommands = [];

    public string LaunchPreview => MomentumProcessController.BuildLaunchArguments(
        MomentumProcessController.DefaultNetConPort, "******");

    partial void OnCommandsExpandedChanged(bool value)
    {
        if (value) RefreshGameCommands();
    }

    [RelayCommand]
    private void RefreshGameCommands()
    {
        var saved = new Dictionary<string, string>();
        var history = new Dictionary<string, string>();
        try
        {
            if (string.IsNullOrWhiteSpace(GameRootPath))
                CommandSummary = "选择游戏根目录后可查看已保存的值。";
            else
            {
                var recovery = new GameSettingsRecovery(GameRootPath);
                (saved, history) = recovery.ReadSettings();
                CommandSummary = $"已读取 config.cfg · {history.Count} 项恢复记录 · {DateTime.Now:HH:mm:ss}";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Text.Json.JsonException or InvalidDataException or NotSupportedException)
        {
            CommandSummary = $"仅显示指令预览。读取失败：{ex.Message}";
        }

        var rows = new List<GameCommandRow>();
        void Add(string name, string value, string detail) =>
            rows.Add(new(value.Length == 0 ? name + "（不设置）" : name + " " + value,
                saved.GetValueOrDefault(name, "—"), history.GetValueOrDefault(name, "—"), detail));

        Add("mom_map_lobbies", "0", "关闭自动加入同地图大厅");
        Add("mom_toasts_enable", "0", "关闭弹窗通知");
        Add("mom_hud_endofrun_autoshow", "0", "关闭通关结算面板");
        Add("mom_hud_speedometer_show", "1", "开启速度显示");
        Add("mom_hud_version_info", "0", "隐藏版本信息");
        Add("cl_showpos", "0", "隐藏位置调试信息");
        Add("cl_drawhud", HideHudInCfg ? "0" : "1", "控制整个 HUD，隐藏后收尾时设为 1");
        Add("fps_max", ForegroundCaptureFpsLimit > 0 ? ForegroundCaptureFpsLimit.ToString() : "",
            "前台 TGA 生成速率上限，0 表示沿用游戏设置");
        Add("host_framerate", (SupersamplingMultiplier * ProjectConstants.FinalOutputFramerate).ToString(),
            $"固定时间步，{SupersamplingMultiplier} 倍 × {ProjectConstants.FinalOutputFramerate} fps");
        Add("mat_queue_mode", "0", "使用同步渲染模式");
        Add("engine_no_focus_sleep", "0", "取消失焦时的额外等待");
        Add("cl_predict", "0", "关闭客户端预测");
        Add("cl_interp_ratio", "2", "设置插值倍率");
        Add("cl_interp", "0.1", "设置插值时间（秒）");
        Add("cl_updaterate", "60", "客户端请求更新率");
        Add("sv_minupdaterate", "60", "本地服务器最低更新率");
        Add("sv_maxupdaterate", "60", "本地服务器最高更新率");
        Add("sv_cheats", "1", "允许录制所需的受限指令");
        Add("sv_lan", "1", "启用局域网模式，随录制进程退出结束");
        GameCommands = rows;
    }
}
