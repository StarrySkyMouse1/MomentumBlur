[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$GameRoot
)

$ErrorActionPreference = 'Stop'
$gameDirectory = (Resolve-Path -LiteralPath $GameRoot).Path
$marker = '// MomentumBlur: hide spectator bar and unregister its independent blur rectangle.'

# Patch the installed version, rather than shipping an old complete HUD layout.
# Refuse an unknown implementation after a game update instead of guessing.
$pattern = '(?m)^\ttoggleBlur\(blur: boolean\) \{\r?\n\t\tif \(blur\) this\.panels\.blur\.AddBlurPanel\(this\.panels\.cp\);\r?\n\t\telse this\.panels\.blur\.RemoveBlurPanel\(this\.panels\.cp\);\r?\n\t\}'
$replacement = @'
	toggleBlur(_blur: boolean) {
		// The HUD customizer and replay startup can change opacity/visibility.
		// Collapse the bar and remove the separate HudBlur registration together.
		this.panels.cp.style.visibility = 'collapse';
		this.panels.blur.RemoveBlurPanel(this.panels.cp);
	}
'@

# CreateLink rebuilds the volatile momentum directory from _momentum. Install
# into that persistent source as well, or the next RAM rebuild loses the fix.
$contentRoots = @((Join-Path $gameDirectory 'momentum'))
$persistentRoot = Join-Path $gameDirectory '_momentum'
if (Test-Path -LiteralPath $persistentRoot -PathType Container) {
    if ((Get-Item -LiteralPath $persistentRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The persistent _momentum source is itself a link. No game files were changed.'
    }
    $contentRoots += $persistentRoot
}

$installs = @()
foreach ($contentRoot in $contentRoots) {
    $sourcePath = Join-Path $contentRoot 'panorama/scripts/hud/spectate.ts'
    $targetPath = Join-Path $contentRoot 'custom/mmod-record-no-replay-bar/panorama/scripts/hud/spectate.ts'
    $source = [IO.File]::ReadAllText($sourcePath)
    if ([regex]::Matches($source, $pattern).Count -ne 1) {
        throw "Unrecognized spectator blur implementation: $sourcePath. No game files were changed."
    }
    if ((Test-Path -LiteralPath $targetPath) -and
        -not ([IO.File]::ReadAllText($targetPath).StartsWith($marker))) {
        throw "Refusing to overwrite an unrecognized custom script: $targetPath"
    }
    $installs += [pscustomobject]@{
        Source = $sourcePath
        Target = $targetPath
        Patched = $marker + "`n" + [regex]::Replace($source, $pattern, $replacement)
    }

    # HudBlur also registers Spectator statically, independently of toggleBlur.
    # Generate this override from the current layout; never ship an old HUD tree.
    $layoutSource = Join-Path $contentRoot 'panorama/layout/hud/hud.xml'
    $layoutTarget = Join-Path $contentRoot 'custom/mmod-record-no-replay-bar/panorama/layout/hud/hud.xml'
    $layoutMarker = '<!-- MomentumBlur: remove static spectator blur registration. -->'
    $layout = [IO.File]::ReadAllText($layoutSource)
    $blurPattern = '(<HudBlurTarget\s+id="HudBlur"\s+blurrects=")Spectator(")'
    $spectatorPattern = '<MomHudSpectate id="Spectator"\s*/>'
    if ([regex]::Matches($layout, $blurPattern).Count -ne 1 -or
        [regex]::Matches($layout, $spectatorPattern).Count -ne 1) {
        throw "Unrecognized static spectator layout: $layoutSource. No game files were changed."
    }
    if ((Test-Path -LiteralPath $layoutTarget) -and
        -not ([IO.File]::ReadAllText($layoutTarget).StartsWith($layoutMarker))) {
        throw "Refusing to overwrite an unrecognized custom layout: $layoutTarget"
    }
    $patchedLayout = [regex]::Replace($layout, $blurPattern, '${1}${2}')
    $patchedLayout = [regex]::Replace($patchedLayout, $spectatorPattern,
        '<MomHudSpectate id="Spectator" style="visibility: collapse;" />')
    # Parse before writing so a malformed layout never reaches the game.
    $null = [xml]$patchedLayout
    $installs += [pscustomobject]@{
        Source = $layoutSource
        Target = $layoutTarget
        Patched = $layoutMarker + "`n" + $patchedLayout
    }
}

# All copies are validated before the first write.
$backupDirectory = Join-Path $env:LOCALAPPDATA ('MomentumModRepair/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$receipts = @()
foreach ($install in $installs) {
    if ((Test-Path -LiteralPath $install.Target) -and
        [IO.File]::ReadAllText($install.Target) -eq $install.Patched) {
        Write-Output "Already installed: $($install.Target)"
        continue
    }
    $copyBackup = Join-Path $backupDirectory ($receipts.Count.ToString())
    New-Item -ItemType Directory -Path $copyBackup -Force | Out-Null
    $sourceName = Split-Path -Leaf $install.Source
    Copy-Item -LiteralPath $install.Source -Destination (Join-Path $copyBackup "original-$sourceName")
    if (Test-Path -LiteralPath $install.Target) {
        Copy-Item -LiteralPath $install.Target -Destination (Join-Path $copyBackup "previous-$sourceName")
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $install.Target) -Force | Out-Null
    [IO.File]::WriteAllText($install.Target, $install.Patched, [Text.UTF8Encoding]::new($false))
    $receipts += [ordered]@{
        Source = $install.Source
        SourceSha256 = (Get-FileHash -LiteralPath $install.Source -Algorithm SHA256).Hash
        Override = $install.Target
        OverrideSha256 = (Get-FileHash -LiteralPath $install.Target -Algorithm SHA256).Hash
        Backup = $copyBackup
        InstalledAt = (Get-Date).ToString('o')
    }
    $receipts | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backupDirectory 'receipt.json') -Encoding utf8
    Write-Output "Installed: $($install.Target)"
}
if ($receipts.Count -gt 0) {
    Write-Output "Backup and receipt: $backupDirectory"
}
Write-Output 'Restart the game AFTER any active capture finishes. Installing does not reload the running HUD.'
Write-Output 'Visual replay verification is still required. Other HUD components remain available.'
