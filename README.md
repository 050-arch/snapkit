# snapkit

Windows 上的截图工具。按 Alt+A 框一下，复制、标注、钉在屏幕上、取字、翻译、长截图、录屏和动图，都在同一条工具栏里。

**[下载最新版](https://github.com/050-arch/snapkit/releases)** · Windows 10 2004 以上 / Windows 11，64 位，免安装

## 开始用

1. 下载 `snapkit-windows-x64-*.zip`，整个解压到一个文件夹，双击 `snapkit.exe`。它会待在屏幕右下角的托盘里。
2. 第一次打开如果提示“Windows 已保护你的电脑”，点“更多信息”，再点“仍要运行”。这是因为程序没有数字签名。
3. 按 Alt+A 截图。没反应多半是微信占用了这个键，可以在 snapkit 的 设置 → 快捷键 里换一个。

取字在本机完成，不上传。翻译和 AI 识图要在设置里填你自己的 API Key，Key 加密保存在本机。

## 从源码构建

需要 .NET 8 SDK。

```powershell
cd windows
dotnet test Ta.sln -c Release
powershell -ExecutionPolicy Bypass -File tools/publish.ps1
```

打好的包在 `windows/artifacts/`。代码结构见 [windows/README.md](./windows/README.md)，每一版改了什么见 [CHANGELOG](./docs/snapkit/CHANGELOG.md)。

## 来源

snapkit 是在 kangarooking 的开源项目 [拓 · Ta](https://github.com/kangarooking/Ta) 的 Windows 版基础上改出来的，谢谢原作者。Ta 原来的介绍放在 [docs/ta](./docs/ta/README.md)。

仓库里的 macOS 代码（`Sources/`、`Package.swift` 等）是 Ta 的原样，snapkit 没有改动，也不维护。

## 许可

[MIT](./LICENSE)。Ta 原作者和 snapkit 的版权声明都保留在里面。安装包里的 `NOTICE.txt` 列出了用到的第三方组件和它们的许可。
