# Sets up AwayMode from this folder: builds AwayMode.exe, fetches HeadsetControl, creates the shortcuts and installs the Claude skill.
# Safe to re-run after pulling changes. Run: powershell -ExecutionPolicy Bypass -File .\install.ps1
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$exe = Join-Path $root 'AwayMode.exe'

# Refuse to run if away right now: rebuilding would replace the exe the watcher is running from
if (Test-Path (Join-Path $root 'state.json')) { throw 'AwayMode is currently away. Run "AwayMode.exe back" first.' }
if ($root.Length -gt 150) { throw 'Install path is too long for .NET Framework; use a shorter folder.' }

# 1. HeadsetControl (pinned release, verified by hash)
$hcVersion = '4.1.0'
$hcHash = '047F0AE26A06D86F6EC5A543166DF20CCD47EE07148C915221AA08B97BC190DD'
$hc = Join-Path $root 'bin\headsetcontrol.exe'
if (-not (Test-Path $hc) -or (Get-FileHash $hc -Algorithm SHA256).Hash -ne $hcHash) {
    New-Item -ItemType Directory -Force (Split-Path $hc) | Out-Null
    $tmp = "$hc.download"
    Invoke-WebRequest -UseBasicParsing "https://github.com/Sapd/HeadsetControl/releases/download/$hcVersion/headsetcontrol-windows-x86_64.exe" -OutFile $tmp
    if ((Get-FileHash $tmp -Algorithm SHA256).Hash -ne $hcHash) { Remove-Item $tmp; throw 'HeadsetControl download hash mismatch' }
    Move-Item -Force $tmp $hc
    Write-Host "HeadsetControl $hcVersion installed"
}

# 2. Build
& cmd /c (Join-Path $root 'build.cmd')
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Write-Host 'Built AwayMode.exe'

# 3. Shortcuts: Desktop, Start menu, and a Startup entry that resumes Away after a reboot
$ws = New-Object -ComObject WScript.Shell
function New-Shortcut($path, $arguments, $icon, $desc) {
    $s = $ws.CreateShortcut($path)
    $s.TargetPath = $exe; $s.Arguments = $arguments; $s.WorkingDirectory = $root
    if ($icon) { $s.IconLocation = $icon }
    $s.Description = $desc; $s.Save()
}
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'AwayMode'
New-Item -ItemType Directory -Force $startMenu | Out-Null
$shortcuts = @(
    @('Away',       'leave',       '%SystemRoot%\System32\shell32.dll,27', 'Leave: close listed apps, throttle the rest, power-save, headset 1-min auto-off, displays off'),
    @('Away Light', 'leave light', '%SystemRoot%\System32\shell32.dll,27', 'Leave without closing apps'),
    @('Back',       'back',        '%SystemRoot%\System32\shell32.dll,15', 'Undo Away (also happens automatically on keyboard/mouse input)')
)
foreach ($dir in @([Environment]::GetFolderPath('Desktop'), $startMenu)) {
    foreach ($s in $shortcuts) { New-Shortcut (Join-Path $dir "$($s[0]).lnk") $s[1] $s[2] $s[3] }
}
New-Shortcut (Join-Path ([Environment]::GetFolderPath('Startup')) 'AwayMode resume.lnk') 'resume' $null 'If the PC restarted while away, keeps Away running until you return'
Write-Host 'Shortcuts created (Desktop, Start menu, Startup)'

# 4. Claude Code skill
$skillDir = Join-Path $env:USERPROFILE '.claude\skills\away-mode'
New-Item -ItemType Directory -Force $skillDir | Out-Null
Copy-Item -Force (Join-Path $root 'skill\away-mode\SKILL.md') $skillDir
Write-Host "Claude skill installed to $skillDir"

& $exe status | Out-String | Write-Host
