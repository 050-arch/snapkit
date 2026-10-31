using System.IO;
using Ta.AgentBridge;
using Ta.AgentBridge.Protocol;

namespace Ta.Settings.Services;

/// <summary>
/// 设置页 Agent 区块的真实实现（snapkit M5）。
///
/// 上游这里用的是内存假实现：“立即清理”“清除记录”只清了内存里的列表，磁盘上的审计文件和
/// 截图缓存原封不动，界面却提示成功（Ta Windows v0.1.0 已知缺陷）。设置窗是独立进程，
/// 这里直接操作常驻 Shell 写下的同一份文件：
/// <list type="bullet">
///   <item>审计：<see cref="TaAgentAuditLog"/>（默认 <c>%LOCALAPPDATA%\snapkit\Agent\audit-v1.json</c>）</item>
///   <item>截图缓存：<see cref="TaAgentArtifactStore"/>（默认 <c>%LOCALAPPDATA%\snapkit\AgentRuns</c>）</item>
/// </list>
/// 安装检测也改为真实探测（上游假实现恒报“已安装”并给出虚构路径）。
/// </summary>
public sealed class LocalAgentBridge : IAgentBridge
{
    private readonly TaAgentAuditLog _audit;
    private readonly TaAgentArtifactStore _artifacts;
    private readonly IReadOnlyList<string> _skillCandidates;
    private readonly IReadOnlyList<string> _cliCandidates;

    public LocalAgentBridge(
        TaAgentAuditLog? audit = null,
        TaAgentArtifactStore? artifacts = null,
        IReadOnlyList<string>? skillCandidates = null,
        IReadOnlyList<string>? cliCandidates = null)
    {
        _audit = audit ?? new TaAgentAuditLog();
        _artifacts = artifacts ?? new TaAgentArtifactStore();
        _skillCandidates = skillCandidates ?? DefaultSkillCandidates();
        _cliCandidates = cliCandidates ?? DefaultCliCandidates();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AgentAuditEntry>> RecentAsync(int limit) => Task.Run(() =>
    {
        IReadOnlyList<AgentAuditEntry> entries = _audit.Recent(limit)
            .Select(e => new AgentAuditEntry(
                e.RequestFingerprint,
                new DateTimeOffset(e.OccurredAtUtc, TimeSpan.Zero),
                e.ClientName,
                e.Method.Raw(),
                e.Succeeded,
                e.DurationMs,
                e.CloudUploaded))
            .ToList();
        return entries;
    });

    /// <inheritdoc />
    public Task ClearAuditAsync() => Task.Run(_audit.Clear);

    /// <inheritdoc />
    public Task<int> ClearArtifactsAsync() => Task.Run(_artifacts.ClearAll);

    /// <inheritdoc />
    public AgentInstallationStatus DetectInstallation() => new(
        _cliCandidates.Any(File.Exists),
        _skillCandidates.Where(Directory.Exists).ToList());

    private static IReadOnlyList<string> DefaultSkillCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[]
        {
            Path.Combine(home, ".codex", "skills", "ta"),
            Path.Combine(home, ".claude", "skills", "ta"),
        };
    }

    private static IReadOnlyList<string> DefaultCliCandidates()
    {
        // Ta.CLI 的输出文件名是 ta.exe（AssemblyName=ta），与主程序并排或在 PATH 上。
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "ta.exe") };
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(directory.Trim(), "ta.exe"));
        }

        return candidates;
    }
}
