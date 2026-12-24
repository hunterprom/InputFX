# Installs, starts, updates and removes InputFX the way a new user would. Meant for a clean build machine:
# it replaces an installed InputFX, so it refuses to run anywhere else.
param([string]$Setup, [string]$Portable, [string]$Version)
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'This test only runs on a GitHub build machine.' }
$Setup = (Resolve-Path $Setup).Path; $Portable = (Resolve-Path $Portable).Path
$out = Join-Path $pwd 'test'; New-Item -ItemType Directory -Force $out | Out-Null
$app = Join-Path $env:LOCALAPPDATA 'Programs\InputFX'; $exe = "$app\InputFX.exe"
$desktop = Join-Path ([Environment]::GetFolderPath('Desktop')) 'InputFX.lnk'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'InputFX.lnk'
$settings = Join-Path $env:APPDATA 'InputFX'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Must($ok, $what) { if (-not $ok) { throw "FAILED: $what" }; Write-Host "ok: $what" }
function WaitFor($ok, $what, $seconds = 30) { for ($i = 0; $i -lt $seconds * 5 -and -not (& $ok); $i++) { Start-Sleep -Milliseconds 200 }; Must (& $ok) $what }
function Run($file, $arguments, $seconds = 120) {
    $p = Start-Process $file -ArgumentList $arguments -PassThru; $null = $p.Handle
    if (-not $p.WaitForExit($seconds * 1000)) { Shot 'stuck'; $p.Kill(); throw "FAILED: $file did not finish" }
    $p.ExitCode
}
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
function Shot($name) {
    try {
        $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds; $m = [Drawing.Bitmap]::new($b.Width, $b.Height)
        $g = [Drawing.Graphics]::FromImage($m); $g.CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size); $m.Save("$out\$name.png")
    } catch { Write-Host "no picture of ${name}: $_" }
}
function Alive { @(Get-Process InputFX -ErrorAction SilentlyContinue) }
function SelfTest($file, $only) {
    $report = Join-Path $settings $(if ($only) { 'selftest-some.txt' } else { 'selftest.txt' })
    $code = Run $file (@('--selftest') + @($only | Where-Object { $_ })) 180
    Get-Content $report | Write-Host
    Must ($code -eq 0 -and -not (Select-String $report -Pattern 'FAILED' -Quiet)) "self-test of $file"
}

# what a person sees first
$p = Start-Process $Setup -PassThru; Start-Sleep 6; Shot '1-installer'
Get-Process | Where-Object { $_.Id -eq $p.Id -or $_.ProcessName -like 'InputFX-Setup*' } | Stop-Process -Force
Start-Sleep 1

Must ((Run $Setup '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$out\install.log") -eq 0) 'installs without questions'
Must ((Get-Item $exe).VersionInfo.ProductVersion -like "$Version*") "version $Version installed for this user"
Must (Test-Path "$app\coreclr.dll") '.NET is included'
Must ((New-Object -ComObject WScript.Shell).CreateShortcut($desktop).TargetPath -eq $exe) 'desktop icon opens it'
Must (Test-Path $menu) 'it is in the Start menu'

SelfTest $exe
SelfTest $Portable 'calibration'

Remove-Item "$settings\config.json" -ErrorAction SilentlyContinue
Start-Process $desktop
WaitFor { (Alive).Count -eq 1 -and (Alive)[0].MainWindowHandle -ne 0 } 'the desktop icon opens a window'
Start-Sleep 4; Shot '2-first-start'
Must ((Alive).Count -eq 1 -and (Alive)[0].Responding) 'it keeps running and answers'
$first = (Alive)[0].Id

if (-not (Test-Path $runKey)) { New-Item $runKey -Force | Out-Null } # a clean Windows has none
New-ItemProperty $runKey -Name InputFX -Value '"C:\old place\InputFX.exe" --minimized' -Force | Out-Null
Must ((Run $Setup '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$out\update.log") -eq 0) 'updates while InputFX is open'
Must (-not (Get-Process -Id $first -ErrorAction SilentlyContinue)) 'the open one was closed first'
Must (Test-Path "$settings\config.json") 'settings are kept'
Must ((Get-ItemProperty $runKey).InputFX -eq "`"$exe`" --minimized") 'start with Windows points to the installed one'

Start-Process $desktop
WaitFor { (Alive).Count -eq 1 -and (Alive)[0].MainWindowHandle -ne 0 } 'it opens again after the update'
$null = Run "$app\unins000.exe" '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
WaitFor { -not (Test-Path $exe) -and -not (Test-Path $desktop) -and -not (Test-Path $menu) } 'uninstalling removes the app and its icons'
WaitFor { -not (Get-Process '_unins*', 'unins000' -ErrorAction SilentlyContinue) } 'the uninstaller finishes'
Must ((Alive).Count -eq 0) 'nothing keeps running'
Write-Host "start with Windows: $((Get-Item $runKey).GetValue('InputFX'))"
Must ($null -eq (Get-Item $runKey).GetValue('InputFX')) 'it no longer starts with Windows'
Must (Test-Path "$settings\config.json") 'settings are kept unless asked otherwise'
if (Test-Path $app) { Write-Host 'left behind:'; Get-ChildItem $app -Recurse | Select-Object -First 20 | Out-String | Write-Host }
Get-Content "$settings\inputfx.log" -Tail 30
