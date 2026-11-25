# Sets up the two things AudioBalance needs for boost above 100% and for levelling:
#
#   Equalizer APO  - a system audio effect by Jonas Thedering (GPLv2). Gives AudioBalance
#                    a preamp and somewhere to run a limiter.
#   LoudMax        - a limiter plugin by Thomas Mundt (freeware). Does the levelling.
#
# WHY THIS IS A SCRIPT THAT DOWNLOADS, AND NOT FILES INSIDE THE INSTALLER.
# Neither is ours to hand out. LoudMax's terms say it may not be distributed without its
# author's permission, and Equalizer APO's licence puts conditions on redistributing it.
# So nothing of theirs is shipped: each is fetched from its own maker, at the moment you
# ask for it, and installed by its own installer.
#
# WHAT IT CHANGES. Only what is missing. It never reinstalls something already there.
#   - Runs the Equalizer APO installer if Equalizer APO is not installed.
#   - Copies LoudMax64.dll into Equalizer APO's VSTPlugins folder if it is not there.
#   - Opens Equalizer APO's Device Selector if Equalizer APO is not enabled on the output
#     you are using right now.
#
# It needs administrator rights (it writes under Program Files) and asks for them itself.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$eapoUrl    = 'https://sourceforge.net/projects/equalizerapo/files/1.4.2/EqualizerAPO-x64-1.4.2.exe/download'
$eapoSha256 = '7403BE7427BBE1936A40DDED082829B6E217FC4F5990FEE5CBA501F0AE055AFA'
$eapoPage   = 'https://sourceforge.net/projects/equalizerapo/'

$loudMaxUrl    = 'https://www.dropbox.com/scl/fi/32w2qx7qtr8d14bzzrnwr/LoudMax_v1_47_WIN_VST2.zip?rlkey=8nnbs9speatvm40fy9iax69kb&st=a1rfyis9&dl=1'
$loudMaxSha256 = '11CEC4559DE5194260432D11949A9E32FC8BBE0B94227D9B555BBDA04641910A'
$loudMaxPage   = 'https://loudmax.blogspot.com'

# The hashes are of the files as downloaded from those addresses on 2026-11-25. They are
# a guard against the download changing underneath us, not proof of who built the file:
# if a hash does not match - most likely because a newer version has been released -
# nothing is run or copied, and the maker's page is opened instead so you can decide.

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-Admin)) {
    Write-Host 'Asking Windows for administrator rights...'
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    return
}

function Get-EapoRoot {
    foreach ($root in @("$env:ProgramFiles\EqualizerAPO", "${env:ProgramFiles(x86)}\EqualizerAPO")) {
        if ((Test-Path "$root\config") -and (Test-Path "$root\EqualizerAPO.dll")) { return $root }
    }
    $null
}

function Get-Verified([string]$Url, [string]$Sha256, [string]$OutFile, [string]$Page, [string]$What) {
    try {
        Invoke-WebRequest -Uri $Url -OutFile $OutFile -UseBasicParsing -UserAgent 'Wget/1.21' -TimeoutSec 180
    } catch {
        Write-Host "Could not download $What ($($_.Exception.Message))." -ForegroundColor Yellow
        Write-Host "Opening its page instead: $Page"
        Start-Process $Page
        return $false
    }

    $actual = (Get-FileHash $OutFile -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) {
        Write-Host "$What downloaded, but it is not the file this script was written for" -ForegroundColor Yellow
        Write-Host "(probably a newer version). Nothing was installed from it."
        Write-Host "Opening its page so you can get it yourself: $Page"
        Remove-Item $OutFile -ErrorAction SilentlyContinue
        Start-Process $Page
        return $false
    }
    $true
}

$work = Join-Path $env:TEMP 'AudioBalance-setup'
New-Item -ItemType Directory -Force -Path $work | Out-Null
$needsRestart = $false

try {
    # --- Equalizer APO ---------------------------------------------------------------
    $root = Get-EapoRoot
    if ($root) {
        Write-Host "Equalizer APO is already installed at $root." -ForegroundColor Green
    } else {
        Write-Host 'Downloading Equalizer APO 1.4.2 from SourceForge...'
        $installer = Join-Path $work 'EqualizerAPO-x64-1.4.2.exe'
        if (Get-Verified $eapoUrl $eapoSha256 $installer $eapoPage 'Equalizer APO') {
            Write-Host ''
            Write-Host 'Its installer will open now. When it shows the list of devices,' -ForegroundColor Cyan
            Write-Host 'tick the headphones or speakers you actually listen through.' -ForegroundColor Cyan
            Start-Process $installer -Wait
            $root = Get-EapoRoot
            $needsRestart = $true
        }
    }

    # --- LoudMax ---------------------------------------------------------------------
    if ($root) {
        $plugins = Join-Path $root 'VSTPlugins'
        New-Item -ItemType Directory -Force -Path $plugins | Out-Null

        if (Test-Path (Join-Path $plugins 'LoudMax64.dll')) {
            Write-Host 'LoudMax is already in place.' -ForegroundColor Green
        } else {
            Write-Host 'Downloading LoudMax 1.47 from its author...'
            $zip = Join-Path $work 'LoudMax_VST2.zip'
            if (Get-Verified $loudMaxUrl $loudMaxSha256 $zip $loudMaxPage 'LoudMax') {
                $unpacked = Join-Path $work 'LoudMax'
                Remove-Item $unpacked -Recurse -Force -ErrorAction SilentlyContinue
                Expand-Archive $zip -DestinationPath $unpacked
                # Only the 64-bit build. Equalizer APO runs inside a 64-bit Windows
                # process and cannot load the 32-bit one that sits beside it in the zip.
                Copy-Item (Join-Path $unpacked 'LoudMax64.dll') $plugins
                Write-Host 'LoudMax installed.' -ForegroundColor Green
            } else {
                Write-Host "When you have it, put LoudMax64.dll in: $plugins"
            }
        }

        # --- Is Equalizer APO attached to the device in use? -------------------------
        # It keeps one registry key per device it is attached to. Windows gives a device
        # a new identity when its driver is reinstalled, which drops it off that list
        # without telling anyone - so this is worth checking even on a working install.
        Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] public class AbEnumerator {}
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAbEnumerator { int Enum(int f, int s, out IntPtr c); int GetDefault(int flow, int role, out IAbDevice d); }
[Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAbDevice { int Activate(ref Guid g, int c, IntPtr p, out IntPtr o); int Open(int a, out IntPtr s); int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id); }
public static class AbDefaultDevice { public static string Id() { var e = (IAbEnumerator)new AbEnumerator(); IAbDevice d; e.GetDefault(0, 1, out d); string s; d.GetId(out s); return s; } }
'@
        $deviceGuid = ([AbDefaultDevice]::Id() -replace '^.*(\{[^}]+\})$', '$1')
        $attached = Test-Path "HKLM:\SOFTWARE\EqualizerAPO\Child APOs\$deviceGuid"

        if ($attached) {
            Write-Host 'Equalizer APO is enabled on the output you are using.' -ForegroundColor Green
        } else {
            Write-Host ''
            Write-Host 'Equalizer APO is NOT enabled on the output you are using.' -ForegroundColor Yellow
            Write-Host 'Its Device Selector will open: tick that device, then press OK.' -ForegroundColor Cyan
            $selector = Join-Path $root 'DeviceSelector.exe'
            if (-not (Test-Path $selector)) { $selector = Join-Path $root 'Configurator.exe' }
            # Started in Equalizer APO's own folder: the Device Selector finds its Qt files
            # relative to where it is started, and fails to open from anywhere else.
            Start-Process $selector -WorkingDirectory $root -Wait
            $needsRestart = $true
        }
    }
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($needsRestart) {
    Write-Host 'Restart the computer to finish. Equalizer APO only starts working on a' -ForegroundColor Cyan
    Write-Host 'device after Windows has reloaded its audio.' -ForegroundColor Cyan
} else {
    Write-Host 'Nothing else to do.' -ForegroundColor Green
}
Write-Host ''
Read-Host 'Press Enter to close'
