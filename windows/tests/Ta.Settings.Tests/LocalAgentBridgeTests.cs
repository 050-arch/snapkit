using System.IO;
using Ta.AgentBridge;
using Ta.Settings.Services;
using Xunit;

namespace Ta.Settings.Tests;

/// <summary>
/// 设置页“立即清理 / 清除记录”接到真实存储（snapkit M5）。
/// 回归：Ta Windows v0.1.0 已知缺陷“清理按钮只清内存，磁盘文件仍在，界面却提示成功”。
/// </summary>
public sealed class LocalAgentBridgeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "snapkit-agent-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private LocalAgentBridge Bridge(out string auditFile, out TaAgentArtifactStore store)
    {
        auditFile = Path.Combine(_root, "Agent", "audit-v1.json");
        store = new TaAgentArtifactStore(Path.Combine(_root, "AgentRuns"));
        return new LocalAgentBridge(
            new TaAgentAuditLog(auditFile),
            store,
            skillCandidates: new[] { Path.Combine(_root, "skills", "ta") },
            cliCandidates: new[] { Path.Combine(_root, "Ta.CLI.exe") });
    }

    [Fact]
    public async Task 立即清理真的删除磁盘上的截图缓存()
    {
        var bridge = Bridge(out _, out var store);
        store.Save(new byte[] { 1, 2, 3 }, "req-1", "capture.png", "image/png", 1, 1);
        store.Save(new byte[] { 4, 5, 6 }, "req-2", "capture.png", "image/png", 1, 1);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_root, "AgentRuns")).Length);

        var cleared = await bridge.ClearArtifactsAsync();

        Assert.Equal(2, cleared);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "AgentRuns")));
        Assert.Equal(0, await bridge.ClearArtifactsAsync());
    }

    [Fact]
    public async Task 清除记录真的删除审计文件()
    {
        var bridge = Bridge(out var auditFile, out _);
        Directory.CreateDirectory(Path.GetDirectoryName(auditFile)!);
        await File.WriteAllTextAsync(auditFile, "[]");

        await bridge.ClearAuditAsync();

        Assert.False(File.Exists(auditFile));
        Assert.Empty(await bridge.RecentAsync(20));
    }

    [Fact]
    public async Task 没有缓存和审计时清理不报错()
    {
        var bridge = Bridge(out _, out _);

        Assert.Equal(0, await bridge.ClearArtifactsAsync());
        await bridge.ClearAuditAsync();
        Assert.Empty(await bridge.RecentAsync(20));
    }

    [Fact]
    public void 安装检测如实反映文件是否存在()
    {
        var bridge = Bridge(out _, out _);
        Assert.False(bridge.DetectInstallation().CliInstalled);
        Assert.False(bridge.DetectInstallation().SkillInstalled);

        Directory.CreateDirectory(Path.Combine(_root, "skills", "ta"));
        File.WriteAllText(Path.Combine(_root, "Ta.CLI.exe"), "");

        var status = bridge.DetectInstallation();
        Assert.True(status.CliInstalled);
        Assert.True(status.SkillInstalled);
    }
}
