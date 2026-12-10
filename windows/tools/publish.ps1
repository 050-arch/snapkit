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

The main window uses the Microsoft Edge WebView2 SDK (BSD-style license,
Copyright (C) Microsoft Corporation, https://aka.ms/webview2).
"@ | Set-Content -Encoding utf8 (Join-Path $stage 'NOTICE.txt')

@"
snapkit $version 使用说明（Windows 10 2004 以上 / Windows 11，64 位）

一、打开
  1. 先把 ZIP 整个解压到一个文件夹，比如 D:\snapkit。不要在压缩包里直接运行。
  2. 双击 snapkit.exe。不用安装，打开后在屏幕右下角的托盘里。
  3. 如果弹出“Windows 已保护你的电脑”，点“更多信息”，再点“仍要运行”。
     这是因为程序没有购买数字签名。

二、截图
  按 Alt+A，拖动框选，然后在工具栏里选要做的事；按 Enter 或双击就是复制。
  按了没反应，多半是微信占用了 Alt+A。到微信 设置 -> 快捷键 里改掉微信的截图键，
  或者到 snapkit 设置 -> 快捷键 里换一个键。

  截全屏    工具栏上的“截全屏”，直接复制整个屏幕。
  长截图    框住要截的内容，点“长截图”，用鼠标滚轮慢慢往下翻，旁边的小图会跟着变长，
            截够了点“完成”，直接就能粘贴。也可以点“自动滚动”，一直滚到底。
  录屏      点红点开始，再按一次 Alt+A 结束。视频在“视频\snapkit”，同时已复制。
  提取文字  在本机识别，不上传。
  翻译、AI 识图  要先在 设置 -> AI 模型 里填自己的 API Key。

  点托盘图标打开主界面：截过的图和录过的屏都在那里，可以再复制、取字、翻译，还能搜图里的字。

三、文件在哪
  自动保存的截图  图片\snapkit\最近截图
  录屏            视频\snapkit
                  想换地方：主界面 -> 设置 -> 文件存在哪
  设置和日志      %LOCALAPPDATA%\snapkit（API Key 加密保存，只有本机本账户能解开）

四、不想用了
  snapkit 默认开机自动启动，可在 主界面 -> 设置 关掉。
  卸载：先关掉开机自动启动，再从托盘退出，删掉这个文件夹。

ta.exe 是给 AI Agent 和脚本用的命令行工具，平时不用管。
"@ | Set-Content -Encoding utf8 (Join-Path $stage 'README.txt')

Write-Host "==> zip $zip" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal

$sizeMb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "done: $zip ($sizeMb MB)" -ForegroundColor Green
