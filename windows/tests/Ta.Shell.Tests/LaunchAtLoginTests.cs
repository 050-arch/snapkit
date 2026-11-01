using Microsoft.Win32;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;

namespace Ta.Shell.Tests;

/// <summary>snapkit：开机自动启动。测试用单独的注册表键，不碰真正的启动项。</summary>
public sealed class LaunchAtLoginTests : IDisposable
{
    private readonly string _keyPath = $@"Software\snapkit-tests\Run-{Guid.NewGuid():N}";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);

    private string? ReadValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
        return key?.GetValue(LaunchAtLogin.ValueName) as string;
    }

    [Fact]
    public void 启动命令给路径加引号并带安静启动参数() =>
        Assert.Equal("\"D:\\download APP\\SNAPKIT\\snapkit.exe\" --autostart",
            LaunchAtLogin.Command(@"D:\download APP\SNAPKIT\snapkit.exe"));

    [Fact]
    public void 开机启动时只进托盘_不弹欢迎窗()
    {
        var plan = AppLaunchPolicy.PlanFor(new[] { AppLaunchPolicy.AutostartArgument });

        Assert.Equal(LaunchAction.None, plan.Action);
        Assert.Equal(AppLaunchMode.Normal, plan.Mode);
        Assert.Equal(LaunchAction.ScheduleWelcome, AppLaunchPolicy.PlanFor(Array.Empty<string>()).Action);
    }

    [Fact]
    public void 开启写入启动项_挪了文件夹会更新路径_关闭删除()
    {
        Assert.Null(LaunchAtLogin.Sync(true, @"D:\old\snapkit.exe", _keyPath));
        Assert.Equal("\"D:\\old\\snapkit.exe\" --autostart", ReadValue());

        Assert.Null(LaunchAtLogin.Sync(true, @"D:\new place\snapkit.exe", _keyPath));
        Assert.Equal("\"D:\\new place\\snapkit.exe\" --autostart", ReadValue());

        Assert.Null(LaunchAtLogin.Sync(false, @"D:\new place\snapkit.exe", _keyPath));
        Assert.Null(ReadValue());

        // 已经关了再关一次也没问题。
        Assert.Null(LaunchAtLogin.Sync(false, @"D:\new place\snapkit.exe", _keyPath));
    }
}
