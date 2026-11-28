# Measures how far one application's loud sound pushes another application down while
# levelling is on - once with the per-application limiter off, once with it on.
#
# WHAT IT DOES TO THE MACHINE WHILE IT RUNS (about two and a half minutes):
#   - closes AudioBalance, and starts it again from its Start Menu shortcut at the end
#   - mutes every other application's sound, and puts it back at the end
#   - plays two test tones with a short louder beep every six seconds
#
# Application B is a steady 440 Hz tone. Application A is a quiet 1 kHz tone with a
# 200 ms burst 20 dB louder every 6 s. The number that matters is "pushed down": how far
# B drops at the output while A bursts. 12.2 dB without the per-application limiter and
# 5.0 dB with it, on 28 Nov 2026.
#
# Needs Equalizer APO on the output device in use, and LoudMax. Run from anywhere:
#   powershell -ExecutionPolicy Bypass -File tools\LevellingProbe\run.ps1
param([int]$Settle = 30, [int]$Measure = 25, [string[]]$Variants = @('false', 'true'))

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out  = Join-Path $here 'out'
New-Item -ItemType Directory -Force $out | Out-Null

# Two copies of the same tiny player under different names, because AudioBalance treats
# one executable as one application however many times it is running.
dotnet build "$here\Probe.csproj" -c Release -o "$out\probe" --nologo -v q
foreach ($name in 'ToneA', 'ToneB') {
    Remove-Item -Recurse -Force "$here\Tone\obj", "$here\Tone\bin" -ErrorAction SilentlyContinue
    dotnet build "$here\Tone\Tone.csproj" -c Release "-p:AssemblyName=$name" -o "$out\$name" --nologo -v q
}
Remove-Item -Recurse -Force "$here\Tone\obj", "$here\Tone\bin" -ErrorAction SilentlyContinue

function Write-Wav([string]$path, [scriptblock]$amplitudeAt, [double]$frequency) {
    $rate = 48000; $n = $rate * 6
    $ms = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $ms
    $bw.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $bw.Write([int](36 + $n * 4)); $bw.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
    $bw.Write([int]16); $bw.Write([int16]1); $bw.Write([int16]2); $bw.Write([int]$rate); $bw.Write([int]($rate * 4)); $bw.Write([int16]4); $bw.Write([int16]16)
    $bw.Write([Text.Encoding]::ASCII.GetBytes('data')); $bw.Write([int]($n * 4))
    for ($i = 0; $i -lt $n; $i++) {
        $a = & $amplitudeAt ($i / $rate)
        $s = [int16]([Math]::Round($a * 32767 * [Math]::Sin(2 * [Math]::PI * $frequency * $i / $rate)))
        $bw.Write($s); $bw.Write($s)
    }
    [IO.File]::WriteAllBytes($path, $ms.ToArray())
}

if (-not (Test-Path "$out\A.wav")) {
    Write-Wav "$out\A.wav" { param($t) if ($t -ge 3.0 -and $t -lt 3.2) { 0.1 } else { 0.01 } } 1000
    Write-Wav "$out\B.wav" { param($t) 0.1 } 440
}

Get-Process AudioBalance -ErrorAction SilentlyContinue | Stop-Process -Force
$a = Start-Process "$out\ToneA\ToneA.exe" -ArgumentList "`"$out\A.wav`"" -PassThru -WindowStyle Hidden
$b = Start-Process "$out\ToneB\ToneB.exe" -ArgumentList "`"$out\B.wav`"" -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 2

try {
    foreach ($variant in $Variants) {
        "===== per-application limiter: $variant ====="
        & "$out\probe\Probe.exe" xmod $variant $a.Id $b.Id $Settle $Measure
        Start-Sleep -Seconds 2
    }
}
finally {
    Stop-Process -Id $a.Id, $b.Id -Force -ErrorAction SilentlyContinue

    $shortcut = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\AudioBalance\AudioBalance.lnk"
    if (Test-Path $shortcut) { explorer.exe $shortcut; 'AudioBalance restarted.' }
    else { 'AudioBalance is not installed - start it yourself.' }
}
