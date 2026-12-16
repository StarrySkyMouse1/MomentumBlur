using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Mmod.Core.Services;

/// <summary>
/// Installs a process-scoped Momentum Mod Panorama custom override
/// (<c>custom/mmod-record-minimal-ui</c>) generated from the currently installed
/// game files. The minimal UI (bottom-center speed number only, no top replay
/// bar or other HUD panels) activates ONLY when the non-archived
/// <c>mom_api_url_frontend</c> ConVar equals
/// <see cref="MomentumProcessController.OfflineFrontendUrl"/> — i.e., exclusively
/// for game instances launched by MomentumBlur. Normal Steam launches are
/// completely unaffected even after crashes or forced termination.
/// </summary>
public static class RecordingMinimalUiService
{
    public const string CustomFolderName = "mmod-record-minimal-ui";
    private const string LegacyNoReplayBarFolderName = "mmod-record-no-replay-bar";

    private const string HudXmlMarker = "<!-- MomentumBlur: recording-only minimal HUD (layout). -->";
    private const string SpectateMarker = "// MomentumBlur: recording-only minimal HUD (spectate).";
    private const string CustomizerMarker = "// MomentumBlur: recording-only minimal HUD (customizer).";
    private const string SpeedometerMarker = "// MomentumBlur: recording-only minimal HUD (speedometer).";

    private const string LegacySpectateMarker = "// MomentumBlur: hide spectator bar and unregister its independent blur rectangle.";
    private const string LegacyHudXmlMarker = "<!-- MomentumBlur: remove static spectator blur registration. -->";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static string PredicateDefinition =>
        $"const isMmodRecordMinimalUi = (): boolean => GameInterfaceAPI.GetSettingString('mom_api_url_frontend') === '{MomentumProcessController.OfflineFrontendUrl}';";

    public static void EnsureInstalled(string gameRoot)
    {
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot))
            throw new DirectoryNotFoundException($"游戏根目录不存在：{gameRoot}");

        var root = Path.GetFullPath(gameRoot);
        var contentRoots = new List<string>();

        var momentumDir = Path.Combine(root, MomentumDirectoryLinkService.MomentumFolderName);
        if (!Directory.Exists(momentumDir))
            throw new DirectoryNotFoundException($"未找到游戏内容目录：{momentumDir}");
        contentRoots.Add(momentumDir);

        var persistentDir = Path.Combine(root, MomentumDirectoryLinkService.BackupFolderName);
        if (Directory.Exists(persistentDir) && !MomentumDirectoryLinkService.IsDirectoryJunction(persistentDir))
            contentRoots.Add(persistentDir);

        // Validate every source file and prepare all outputs before writing anything.
        var plannedWrites = new List<(string TargetPath, string Content)>();
        var legacyToDisable = new List<string>();

        foreach (var contentRoot in contentRoots)
        {
            var customRoot = Path.Combine(contentRoot, "custom", CustomFolderName);

            var hudXmlSource = Path.Combine(contentRoot, "panorama", "layout", "hud", "hud.xml");
            var hudXmlTarget = Path.Combine(customRoot, "panorama", "layout", "hud", "hud.xml");
            plannedWrites.Add((hudXmlTarget, BuildPatchedHudXml(hudXmlSource, hudXmlTarget)));

            var spectateSource = Path.Combine(contentRoot, "panorama", "scripts", "hud", "spectate.ts");
            var spectateTarget = Path.Combine(customRoot, "panorama", "scripts", "hud", "spectate.ts");
            plannedWrites.Add((spectateTarget, BuildPatchedSpectateTs(spectateSource, spectateTarget)));

            var customizerSource = Path.Combine(contentRoot, "panorama", "scripts", "hud", "customizer.ts");
            var customizerTarget = Path.Combine(customRoot, "panorama", "scripts", "hud", "customizer.ts");
            plannedWrites.Add((customizerTarget, BuildPatchedCustomizerTs(customizerSource, customizerTarget)));

            var speedometerSource = Path.Combine(contentRoot, "panorama", "scripts", "hud", "speedometer.ts");
            var speedometerTarget = Path.Combine(customRoot, "panorama", "scripts", "hud", "speedometer.ts");
            plannedWrites.Add((speedometerTarget, BuildPatchedSpeedometerTs(speedometerSource, speedometerTarget)));

            CollectOwnedLegacyOverrides(contentRoot, legacyToDisable);
        }

        foreach (var (targetPath, content) in plannedWrites)
        {
            if (File.Exists(targetPath) && string.Equals(File.ReadAllText(targetPath, Utf8NoBom), content, StringComparison.Ordinal))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllText(targetPath, content, Utf8NoBom);
        }

        // Disable the older unconditional hide-replay-bar override so normal
        // Steam launches regain their regular spectator/replay bar.
        foreach (var legacyFile in legacyToDisable)
        {
            var disabledPath = legacyFile + ".disabled";
            File.Move(legacyFile, disabledPath, overwrite: true);
        }
    }

    private static string BuildPatchedHudXml(string sourcePath, string targetPath)
    {
        EnsureSourceAndSafeTarget(sourcePath, targetPath, HudXmlMarker);
        var source = File.ReadAllText(sourcePath, Utf8NoBom);

        var blurPattern = @"(<HudBlurTarget\s+id=""HudBlur""\s+blurrects="")Spectator("")";
        if (Regex.Matches(source, blurPattern).Count != 1)
            throw new InvalidOperationException($"无法识别的 hud.xml 模糊注册结构，已拒绝写入：{sourcePath}");

        var patched = HudXmlMarker + "\n" + Regex.Replace(source, blurPattern, "${1}${2}");
        _ = XDocument.Parse(patched);
        return patched;
    }

    private static string BuildPatchedSpectateTs(string sourcePath, string targetPath)
    {
        EnsureSourceAndSafeTarget(sourcePath, targetPath, SpectateMarker);
        var source = File.ReadAllText(sourcePath, Utf8NoBom);

        const string collapseGuard =
            "\n\t\tif (isMmodRecordMinimalUi()) {\n" +
            "\t\t\tthis.panels.cp.style.visibility = 'collapse';\n" +
            "\t\t\tthis.panels.cp.style.opacity = 0;\n" +
            "\t\t\tthis.panels.cp.style.height = '0px';\n" +
            "\t\t\tthis.panels.cp.style.padding = '0px';\n" +
            "\t\t\tthis.panels.cp.style.backgroundColor = 'rgba(0, 0, 0, 0)';\n" +
            "\t\t\tthis.panels.cp.style.boxShadow = 'none';\n" +
            "\t\t\tthis.panels.cp.ClearPanelEvent('onmouseover');\n" +
            "\t\t\tthis.panels.cp.ClearPanelEvent('onmouseout');\n" +
            "\t\t\tthis.panels.blur.RemoveBlurPanel(this.panels.cp);\n" +
            "\t\t\treturn;\n" +
            "\t\t}";

        var patched = source;
        patched = ReplaceExactlyOnce(patched, @"(?m)^\thandleHoverAndBlur\(fadeout: boolean\) \{", "$0" + collapseGuard, sourcePath, "handleHoverAndBlur");
        patched = ReplaceExactlyOnce(patched, @"(?m)^\ttoggleBlur\(blur: boolean\) \{", "$0" + collapseGuard, sourcePath, "toggleBlur");
        patched = ReplaceExactlyOnce(patched, @"(?m)^\tonPanelLoad\(\) \{", "$0" + collapseGuard, sourcePath, "onPanelLoad");
        patched = ReplaceExactlyOnce(patched, @"(?m)^\tupdate\(\) \{", "$0" + collapseGuard, sourcePath, "update");
        patched = ReplaceExactlyOnce(patched, @"(?m)^\tonSpectatorModeChange\(newMode: SpectateMode\) \{", "$0" + collapseGuard, sourcePath, "onSpectatorModeChange");

        return SpectateMarker + "\n" + PredicateDefinition + "\n" + patched;
    }

    private static string BuildPatchedCustomizerTs(string sourcePath, string targetPath)
    {
        EnsureSourceAndSafeTarget(sourcePath, targetPath, CustomizerMarker);
        var source = File.ReadAllText(sourcePath, Utf8NoBom);

        const string targetLine = @"(?m)^\t\tconst savedLayout = preset && this\.getPresetLayout\(preset\);";
        const string minimalBranch =
            "\t\tif (isMmodRecordMinimalUi()) {\n" +
            "\t\t\tconst minimalLayout: HudLayout = {};\n" +
            "\t\t\tfor (const [id, comp] of Object.entries(HudCustomizerHandler.defaultLayout)) {\n" +
            "\t\t\t\tif (id === 'Speedometer') {\n" +
            "\t\t\t\t\tminimalLayout[id] = {\n" +
            "\t\t\t\t\t\t...comp,\n" +
            "\t\t\t\t\t\tenabled: true,\n" +
            "\t\t\t\t\t\toffsetX: 800,\n" +
            "\t\t\t\t\t\toffsetY: 960,\n" +
            "\t\t\t\t\t\twidth: 320,\n" +
            "\t\t\t\t\t\tdynamicStyles: {\n" +
            "\t\t\t\t\t\t\t...(comp.dynamicStyles ?? {}),\n" +
            "\t\t\t\t\t\t\tmainAxisFontSize: 26,\n" +
            "\t\t\t\t\t\t\tbackgroundColor: 'rgba(0, 0, 0, 0)'\n" +
            "\t\t\t\t\t\t}\n" +
            "\t\t\t\t\t};\n" +
            "\t\t\t\t} else if (id === 'Spectator') {\n" +
            "\t\t\t\t\tminimalLayout[id] = {\n" +
            "\t\t\t\t\t\t...comp,\n" +
            "\t\t\t\t\t\tenabled: true,\n" +
            "\t\t\t\t\t\tdynamicStyles: {\n" +
            "\t\t\t\t\t\t\t...(comp.dynamicStyles ?? {}),\n" +
            "\t\t\t\t\t\t\tshowOnHover: true,\n" +
            "\t\t\t\t\t\t\tblur: false,\n" +
            "\t\t\t\t\t\t\tbackgroundColor: 'rgba(0, 0, 0, 0)',\n" +
            "\t\t\t\t\t\t\tshadowColor: 'rgba(0, 0, 0, 0)'\n" +
            "\t\t\t\t\t\t}\n" +
            "\t\t\t\t\t};\n" +
            "\t\t\t\t} else if (id === 'CustomizerSettings') {\n" +
            "\t\t\t\t\tminimalLayout[id] = { ...comp, enabled: true };\n" +
            "\t\t\t\t} else {\n" +
            "\t\t\t\t\tminimalLayout[id] = { ...comp, enabled: false };\n" +
            "\t\t\t\t}\n" +
            "\t\t\t}\n" +
            "\t\t\tthis.currentPreset = 'default';\n" +
            "\t\t\tHudCustomizerHandler.presetLayout = minimalLayout;\n" +
            "\t\t\treturn;\n" +
            "\t\t}\n\n" +
            "\t\tconst savedLayout = preset && this.getPresetLayout(preset);";

        var patched = ReplaceExactlyOnce(source, targetLine, minimalBranch, sourcePath, "initializeLayouts");
        return CustomizerMarker + "\n" + PredicateDefinition + "\n" + patched;
    }

    private static string BuildPatchedSpeedometerTs(string sourcePath, string targetPath)
    {
        EnsureSourceAndSafeTarget(sourcePath, targetPath, SpeedometerMarker);
        var source = File.ReadAllText(sourcePath, Utf8NoBom);

        const string targetLine = @"(?m)^\t\tconst settings = SpeedometerSettingsAPI\.GetCurrentGamemodeSettings\(\);";
        const string replacement =
            "\t\tconst settings = isMmodRecordMinimalUi()\n" +
            "\t\t\t? ([{\n" +
            "\t\t\t\t\tcustom_label: '#Speedometer_Preset_Name_HorizontalSpeed',\n" +
            "\t\t\t\t\ttype: 0,\n" +
            "\t\t\t\t\tcolor_type: 0,\n" +
            "\t\t\t\t\tenabled_axes: [true, true, false]\n" +
            "\t\t\t\t}] as SpeedometerSettingsAPI.Settings[])\n" +
            "\t\t\t: SpeedometerSettingsAPI.GetCurrentGamemodeSettings();";

        var patched = ReplaceExactlyOnce(source, targetLine, replacement, sourcePath, "onSettingsUpdate");
        return SpeedometerMarker + "\n" + PredicateDefinition + "\n" + patched;
    }

    private static void EnsureSourceAndSafeTarget(string sourcePath, string targetPath, string expectedMarker)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException($"未找到游戏 Panorama 源文件：{sourcePath}", sourcePath);

        if (File.Exists(targetPath))
        {
            var existing = File.ReadAllText(targetPath, Utf8NoBom);
            if (!existing.StartsWith(expectedMarker, StringComparison.Ordinal))
                throw new InvalidOperationException($"目标覆盖文件非本工具生成，已拒绝覆盖：{targetPath}");
        }
    }

    private static string ReplaceExactlyOnce(string input, string pattern, string replacement, string sourcePath, string label)
    {
        var matches = Regex.Matches(input, pattern);
        if (matches.Count != 1)
            throw new InvalidOperationException($"游戏脚本结构与预期不符（{label} 匹配 {matches.Count} 处），已拒绝写入：{sourcePath}");

        return Regex.Replace(input, pattern, replacement);
    }

    private static void CollectOwnedLegacyOverrides(string contentRoot, List<string> results)
    {
        var legacyRoot = Path.Combine(contentRoot, "custom", LegacyNoReplayBarFolderName);
        var candidates = new[]
        {
            (Path.Combine(legacyRoot, "panorama", "scripts", "hud", "spectate.ts"), LegacySpectateMarker),
            (Path.Combine(legacyRoot, "panorama", "layout", "hud", "hud.xml"), LegacyHudXmlMarker),
        };

        foreach (var (path, marker) in candidates)
        {
            if (!File.Exists(path))
                continue;

            var content = File.ReadAllText(path, Utf8NoBom);
            if (content.StartsWith(marker, StringComparison.Ordinal))
                results.Add(path);
        }
    }
}
