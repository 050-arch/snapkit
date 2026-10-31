<#
.SYNOPSIS
  Build the snapkit portable ZIP (self-contained win-x64, no .NET install needed).

.DESCRIPTION
  Publishes snapkit.exe (Ta.Shell), snapkit.Settings.exe (Ta.Settings) and ta.exe (Ta.CLI)
  into one folder, adds LICENSE / NOTICE / README, and zips it as
  windows\artifacts\snapkit-windows-x64-v<Version>.zip.

  The version comes from windows\Directory.Build.props.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File windows\tools\publish.ps1
#>
[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    # ReadyToRun trades ~30% more disk for faster cold start (tray launch, settings window).
    [switch]$NoReadyToRun
)

$ErrorActionPreference = 'Stop'
$windows = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $windows

[xml]$props = Get-Content (Join-Path $windows 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'Version not found in windows\Directory.Build.props' }

$arch = $Runtime -replace '^win-', ''
$name = "snapkit-windows-$arch-v$version"
$artifacts = Join-Path $windows 'artifacts'
$stage = Join-Path $artifacts $name
$zip = Join-Path $artifacts "$name.zip"

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
if (Test-Path $zip) { Remove-Item -Force $zip }
New-Item -ItemType Directory -Force $stage | Out-Null

$projects = @(
    'src\Ta.Shell\Ta.Shell.csproj',       # snapkit.exe
    'src\Ta.Settings\Ta.Settings.csproj', # snapkit.Settings.exe
    'src\Ta.CLI\Ta.CLI.csproj'            # ta.exe
)
$r2r = if ($NoReadyToRun) { 'false' } else { 'true' }

foreach ($project in $projects) {
    Write-Host "==> dotnet publish $project" -ForegroundColor Cyan
    # All three share one self-contained runtime; identical runtime files simply overwrite each other.
    & dotnet publish (Join-Path $windows $project) -c Release -r $Runtime --self-contained true `
        -o $stage -p:PublishReadyToRun=$r2r -p:DebugType=none -nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $project" }
}

foreach ($exe in 'snapkit.exe', 'snapkit.Settings.exe', 'ta.exe') {
    if (-not (Test-Path (Join-Path $stage $exe))) { throw "missing $exe in publish output" }
}

Copy-Item (Join-Path $repo 'LICENSE') (Join-Path $stage 'LICENSE.txt')

@"
snapkit $version
Copyright (c) 2026 snapkit contributors.

snapkit is based on Ta (拓) by kangarooking, https://github.com/kangarooking/Ta,
licensed under the MIT License. The original copyright and license text are kept
in LICENSE.txt.

This package bundles the .NET 8 runtime (MIT License, Copyright (c) .NET Foundation
and Contributors), https://github.com/dotnet/runtime.

Text recognition (ocr-models\) uses PaddleOCR PP-OCRv6 models (Apache License 2.0,
https://github.com/PaddlePaddle/PaddleOCR) in the ONNX conversion published by RapidOCR
(Apache License 2.0, https://github.com/RapidAI/RapidOCR), run with ONNX Runtime
(MIT License, Copyright (c) Microsoft Corporation, https://github.com/microsoft/onnxruntime).
"@ | Set-Content -Encoding utf8 (Join-Path $stage 'NOTICE.txt')

@"
snapkit $version (portable, Windows 10 2004+ / Windows 11, x64)

Start
  Double-click snapkit.exe. It lives in the tray; no installer, no .NET install needed.
  Press Alt+A to capture (like WeChat). Select a region, then pick an action on the toolbar:
  annotate, translate, extract text, AI, long screenshot, record, save, pin, or Enter to copy.
  Record (the red dot) records the selected region to MP4 with the computer's sound;
  press Alt+A again or click 完成 to stop. To also record your microphone, turn on
  Settings -> 常规 -> 录屏时录麦克风.
  Extract text and translate run text recognition on this PC (PaddleOCR, no upload). The result
  keeps the screenshot's layout: same line breaks, blank lines, indentation and columns, and the
  letters exactly as shown. Translation goes line by line, so the translation has the same lines.
  The other actions have no hotkey by default; bind them in Settings -> 快捷键 if you want.
  If Alt+A does nothing, another app (e.g. WeChat) holds it: change one of the two.
  Settings: tray icon -> 设置, or run snapkit.Settings.exe.

Data
  Settings, keys (DPAPI-encrypted) and logs: %LOCALAPPDATA%\snapkit
  Quick-save screenshots (Ctrl+S in the capture overlay): Pictures\snapkit
  Screen recordings: Videos\snapkit (the file is also copied, so Ctrl+V pastes it into a chat)

Command line / Agent
  ta.exe is the CLI for agents and scripts (for example: ta.exe status).

Start at login
  Press Win+R, run shell:startup, and put a shortcut to snapkit.exe there.

Uninstall
  Quit snapkit from the tray, delete this folder, and optionally delete
  %LOCALAPPDATA%\snapkit.
"@ | Set-Content -Encoding utf8 (Join-Path $stage 'README.txt')

Write-Host "==> zip $zip" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

$sizeMb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "done: $zip ($sizeMb MB)" -ForegroundColor Green
