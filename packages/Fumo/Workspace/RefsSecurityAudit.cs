using FuFuReFS;

namespace Fumo;

/// <summary>
/// 显式按需离线安全审计入口（Windows Owner / Group / DACL 与命名数据流 ADS）。
/// 仅供诊断与合规命令显式调用，绝不接入克隆、同步、分叉或检查点热路径。
/// </summary>
public static class RefsSecurityAudit
{
    public static SecurityAuditReport Audit(string path, int? maxEntries = null, int? maxDepth = null,
        int? maxSecurityDescriptorBytes = null, int? maxStreamBufferBytes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var options = new SecurityAuditOptions
        {
            MaxEntries = maxEntries ?? SecurityAuditOptions.DefaultMaxEntries,
            MaxDepth = maxDepth ?? SecurityAuditOptions.DefaultMaxDepth,
            MaxSecurityDescriptorBytes = maxSecurityDescriptorBytes ?? SecurityAuditOptions.DefaultMaxSecurityDescriptorBytes,
            MaxStreamBufferBytes = maxStreamBufferBytes ?? SecurityAuditOptions.DefaultMaxStreamBufferBytes,
        };
        return ReFS.AuditSecurity(path, options, cancellationToken);
    }
}
