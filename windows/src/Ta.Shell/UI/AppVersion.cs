using System.Reflection;

namespace Ta.Shell.UI;

/// <summary>
/// 版本号。对应 Mac 版 <c>AIScreenshotCore.version</c>（MenuBarContentView.swift:138）。
/// </summary>
public static class AppVersion
{
    /// <summary>
    /// 当前版本，形如 <c>v0.1.0</c>。
    ///
    /// snapkit M6：从程序集 <c>AssemblyInformationalVersion</c> 读取，
    /// 唯一来源是 <c>windows/Directory.Build.props</c> 的 <c>Version</c>。
    /// </summary>
    public static string Current { get; } = "v" + (
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0");
}
