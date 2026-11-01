using Microsoft.Win32;
using Ta.Shell.Orchestration;

namespace Ta.Shell.Platform;

/// <summary>
/// snapkit：开机自动启动。写在当前用户的
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>，不需要管理员权限；
/// 任务管理器“启动应用”里能看到并关掉。
///
/// 每次启动按设置同步一次，所以把 snapkit 挪到别的文件夹后，开机启动的路径也会跟着更新。
/// </summary>
public static class LaunchAtLogin
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public const string ValueName = "snapkit";

    /// <summary>开机启动时执行的命令：带 <see cref="AppLaunchPolicy.AutostartArgument"/>，只进托盘不弹欢迎窗。</summary>
    public static string Command(string exePath) => $"\"{exePath}\" {AppLaunchPolicy.AutostartArgument}";

    /// <summary>按设置写入或删除 Run 项。返回错误说明，成功时为 null。</summary>
    public static string? Sync(bool enabled, string exePath, string keyPath = RunKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
            if (enabled)
            {
                var command = Command(exePath);
                if (!string.Equals(key.GetValue(ValueName) as string, command, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(ValueName, command, RegistryValueKind.String);
                }
            }
            else if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return null;
        }
        catch (Exception error)
        {
            return error.Message;
        }
    }
}
