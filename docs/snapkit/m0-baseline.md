# M0 基线（2026-10-30）

机器：Windows 11，主屏 1920×1080，缩放 100%。代码：上游 Ta `7154e35` + M0 埋点。

## 1. 整屏冻结耗时（`windows/tools/CaptureBench`，每条路径 15 次）

| 路径 | 首次 | 中位 | 范围 |
|---|---|---|---|
| WGC（Ta 现用） | 1389 ms | 46.4 ms | 30–47 ms |
| GDI BitBlt + BGRA→RGBA | 24 ms | 16.5 ms | 13–19 ms |

复测：`dotnet run -c Release --project windows\tools\CaptureBench -- 15`

## 2. 端到端唤起延迟（`[latency]` 日志）

触发 → 覆盖层可见，`Ta.Shell` 启动后第一次截图：

| 阶段 | 耗时 |
|---|---|
| freeze（整屏冻结） | 2071.6 ms |
| overlay（建线程、建窗口、显示） | 84.4 ms |
| **total** | **2155.9 ms** |

热启动（第二次及以后）的端到端值未测到：覆盖层的键盘钩子不响应模拟按键，自动化无法关闭覆盖层。可按 4.1 目标手动测：按快捷键几次，看 `%LOCALAPPDATA%\snapkit\logs\ta-shell-*.log` 里的 `[latency]` 行。

## 3. 结论

1. **冷启动是最大问题**：首次截图要 2 秒以上，几乎全花在 WGC 初始化上。
2. **热启动也不够快**：WGC 单帧约 46 ms，加上每次新建覆盖层线程和窗口（首次 84 ms），离“按下即出”还有距离。
3. **GDI 快约 3 倍且没有冷启动代价**，适合作为 M1 的默认冻结路径；WGC 保留为兜底并在后台预热。
4. 覆盖层目前是盖在**实时桌面**上的半透明黑窗，并没有显示冻结帧；冻结帧只用于事后裁剪。微信是直接显示冻结画面。M1/M2 改为覆盖层绘制冻结帧。
5. 窗口吸附未接通（`PlatformSelectionOverlay.PrepareStartContext` 里 `snapTargets` 恒为空），M2 处理。

## 4. M0 期间的其他改动

为了与已安装的上游 Ta 同时运行、互不干扰：

- 单实例互斥量：`Local\snapkit.Shell.SingleInstance`
- 命令管道：`snapkit\shell-commands`；Agent 管道：`\\.\pipe\snapkit\agent-v1`
- 数据目录：`%LOCALAPPDATA%\snapkit`（设置、日志、密钥、Agent 记录），OCR 增强包目录 `%APPDATA%\snapkit`
