using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mmod.Core.Services;

// Keep the journal beside config.cfg so Debug, Release and portable builds
// share the same recovery state. Never replay commands from the journal.
public sealed class GameSettingsRecovery
{
    private readonly string _config;
    private readonly string _journal;
    private sealed record Change(double Original, double Applied);
    private static readonly Regex Setting = new(
        @"^(?:\xEF\xBB\xBF)?[ \t]*(?<key>mom_map_lobbies|mom_toasts_enable|mom_hud_endofrun_autoshow|mom_hud_speedometer_show|mom_hud_version_info|fps_max|engine_no_focus_sleep|mat_queue_mode|cl_showpos|cl_predict|cl_interp_ratio|cl_interp|cl_updaterate|sv_minupdaterate|sv_maxupdaterate|sv_cheats|host_framerate)[ \t]+""?(?<value>-?\d+(?:\.\d+)?)""?[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public GameSettingsRecovery(string gameRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);
        _config = Path.Combine(Path.GetFullPath(gameRoot), "momentum", "cfg", "config.cfg");
        _journal = _config + ".momentumblur.json";
    }

    public bool Pending => File.Exists(_journal);

    public (Dictionary<string, string> Saved, Dictionary<string, string> History) ReadSettings()
    {
        var saved = new Dictionary<string, string>();
        var config = Encoding.Latin1.GetString(File.ReadAllBytes(_config));
        foreach (Match match in Setting.Matches(config))
            saved[match.Groups["key"].Value] = match.Groups["value"].Value;
        var history = new Dictionary<string, string>();
        if (Pending)
            foreach (var (name, value) in Load())
                if (value is not null)
                    history[name] = FormattableString.Invariant($"{value.Original} → {value.Applied}");
        return (saved, history);
    }

    private Dictionary<string, Change> Load() =>
        JsonSerializer.Deserialize<Dictionary<string, Change>>(File.ReadAllBytes(_journal))
        ?? throw new InvalidDataException("录制设置恢复记录无效。");

    internal void Remember(string key, double original, double applied)
    {
        if (original == applied) return;
        var changes = Pending ? Load() : new Dictionary<string, Change>();
        if (changes.TryGetValue(key, out var prior))
        {
            if (prior.Applied == applied) return;
            original = prior.Original;
        }
        changes[key] = new(original, applied);
        var temp = _journal + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, changes);
            stream.Flush(true);
        }
        File.Move(temp, _journal, true);
    }

    public static bool GameRunning()
    {
        var processes = Process.GetProcessesByName("momentum");
        foreach (var process in processes) process.Dispose();
        return processes.Length != 0;
    }

    public string Restore(bool enableLobbyIfMissing = false)
    {
        var pending = Pending;
        if (!pending && !enableLobbyIfMissing) return "没有待恢复的录制设置。";
        if (GameRunning()) throw new InvalidOperationException("请先退出 Momentum Mod，再恢复游戏设置。");
        var changes = pending ? Load() : new Dictionary<string, Change> { ["mom_map_lobbies"] = new(1, 0) };

        // Latin1 maps bytes one-to-one, including non-ASCII bindings and any BOM.
        var bytes = File.ReadAllBytes(_config);
        var updatedKeys = new List<string>();
        var text = Setting.Replace(Encoding.Latin1.GetString(bytes), match =>
        {
            var key = match.Groups["key"].Value;
            var value = match.Groups["value"];
            if (!changes.TryGetValue(key, out var change) ||
                !double.TryParse(value.Value, CultureInfo.InvariantCulture, out var current) ||
                current != change.Applied || current == change.Original) return match.Value;
            updatedKeys.Add(key);
            var offset = value.Index - match.Index;
            return match.Value.Remove(offset, value.Length).Insert(offset, change.Original.ToString(CultureInfo.InvariantCulture));
        });

        if (updatedKeys.Count > 0)
        {
            var updated = Encoding.Latin1.GetBytes(text);
            var temp = _config + ".momentumblur.tmp";
            var backup = _config + $".momentumblur-{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak";
            File.WriteAllBytes(temp, updated);
            if (GameRunning() || !File.ReadAllBytes(_config).SequenceEqual(bytes))
                throw new IOException("游戏已启动或配置已变化，请退出游戏后重新恢复。");
            File.Replace(temp, _config, backup);
            if (!File.ReadAllBytes(_config).SequenceEqual(updated))
                throw new IOException($"恢复后校验失败，原文件备份在 {backup}");
        }
        if (pending) File.Delete(_journal);
        return updatedKeys.Count == 0 ? "没有匹配的录制残留，已保留当前配置。" :
            $"已恢复 {updatedKeys.Count} 项游戏设置：{string.Join("、", updatedKeys)}。";
    }
}
