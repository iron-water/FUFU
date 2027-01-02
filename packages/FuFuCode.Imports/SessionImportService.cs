using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Fumo.Kernel;

namespace FuFuCode.Imports;

/// <summary>
/// 统一外部 Agent 会话历史导入编排器（发现 / 扫描 / 预览 / 原子导入与增量同步）。
/// 严禁修改任何外部源文件；所有落盘操作通过 staging -> 原子 Move + 单事务 SQLite 登记完成。
/// </summary>
public sealed class SessionImportService(SessionImportRegistry? registry = null)
{
    private readonly SessionImportRegistry _registry = registry ?? SessionImportRegistry.Default;

    public SessionImportRegistry Registry => _registry;

    /// <summary>列出本机全部已注册导入源及其默认目录可用状态。</summary>
    public IReadOnlyList<HostImportSourceInfo> ListSources(AppDataLayout layout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var result = new List<HostImportSourceInfo>();
        foreach (var source in _registry.All())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var roots = source.DefaultRoots(layout)
                .Where(r => !string.IsNullOrWhiteSpace(r) && (Directory.Exists(r) || File.Exists(r)))
                .Distinct(PlatformFs.PathComparer)
                .ToArray();
            var count = 0;
            if (roots.Length > 0)
            {
                try
                {
                    var ctx = new ImportDiscoveryContext(layout, roots, IncludeSubagents: false);
                    count = source.Discover(ctx, cancellationToken).Count();
                }
                catch { count = 0; }
            }
            result.Add(new HostImportSourceInfo(
                Id: source.SourceId,
                DisplayName: source.DisplayName,
                Badge: source.Badge,
                Available: roots.Length > 0,
                DetectedRoots: roots,
                EstimatedSessions: count,
                Description: source.Description,
                Aliases: source.Aliases));
        }
        return result;
    }

    /// <summary>扫描外部会话候选并对照本机 SQLite 溯源表计算四态同步状态（new/unchanged/updatable/diverged）。</summary>
    public HostImportScanResult Scan(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        HostImportScanArgs args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(args);

        var warnings = new List<string>();
        var selectedSources = _registry.Resolve(args.Sources);
        var candidates = DiscoverAndDedupe(layout, selectedSources, args.FromPaths, args.IncludeSubagents, warnings, cancellationToken);
        var existingByOrigin = LoadOriginMap(metadata);
        var sessionCache = LoadSessionMap(metadata);

        var scopePath = args.AllProjects ? null : args.ScopePath;
        var query = string.IsNullOrWhiteSpace(args.Query) ? null : args.Query.Trim();
        var results = new List<HostImportCandidate>();

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ImportHelpers.MatchesScope(candidate.OriginalWorkspace, scopePath))
                continue;

            var resolved = ImportHelpers.ResolveExistingWorkspace(candidate.OriginalWorkspace);
            var (syncStatus, existingSession) = ClassifySyncStatus(candidate, existingByOrigin, sessionCache);
            if (!args.IncludeUnchanged && syncStatus == ImportSyncStatuses.Unchanged)
                continue;

            if (query is not null && !MatchesQuery(candidate, existingSession, query))
                continue;

            results.Add(ToHostCandidate(candidate, resolved?.Path, resolved?.FoldedFrom, syncStatus, existingSession));
        }

        results.Sort((a, b) => (b.UpdatedUtc ?? b.StartedUtc ?? DateTimeOffset.MinValue)
            .CompareTo(a.UpdatedUtc ?? a.StartedUtc ?? DateTimeOffset.MinValue));

        var sourceInfos = ListSources(layout, cancellationToken);
        return new HostImportScanResult(results, sourceInfos, warnings);
    }

    /// <summary>只读预览单条外部会话的首末轮内容、工具/图片/思考统计与解析告警（不落盘）。</summary>
    public HostImportPreviewResult Preview(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        HostImportPreviewArgs args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(args);

        ISessionImportSource? source = null;
        if (!string.IsNullOrWhiteSpace(args.SourceId) && !string.Equals(args.SourceId, "auto", StringComparison.OrdinalIgnoreCase))
            source = _registry.Find(args.SourceId);

        if (source is null && !string.IsNullOrWhiteSpace(args.SourcePath))
            source = _registry.SniffSourcesForPath(args.SourcePath, _registry.All()).FirstOrDefault();

        if (source is null)
            throw new ArgumentException($"无法识别外部会话来源（source={args.SourceId}, path={args.SourcePath}）。");

        var ctx = new ImportDiscoveryContext(layout,
            string.IsNullOrWhiteSpace(args.SourcePath) ? null : [args.SourcePath],
            IncludeSubagents: true);
        var discovered = source.Discover(ctx, cancellationToken).ToList();
        var match = discovered.FirstOrDefault(c =>
            (!string.IsNullOrWhiteSpace(args.SourcePath) && PlatformFs.PathComparer.Equals(Path.GetFullPath(c.SourcePath), Path.GetFullPath(args.SourcePath)) &&
             (string.IsNullOrWhiteSpace(args.BranchId) || string.Equals(c.BranchId, args.BranchId, StringComparison.Ordinal))) ||
            (!string.IsNullOrWhiteSpace(args.ExternalId) && string.Equals(c.ExternalId, args.ExternalId, StringComparison.OrdinalIgnoreCase) &&
             (string.IsNullOrWhiteSpace(args.BranchId) || string.Equals(c.BranchId, args.BranchId, StringComparison.Ordinal))))
            ?? discovered.FirstOrDefault()
            ?? throw new FileNotFoundException($"未找到可预览的外部会话：{args.SourcePath ?? args.ExternalId}");

        var doc = source.Parse(match, cancellationToken);
        var existingByOrigin = LoadOriginMap(metadata);
        var sessionCache = LoadSessionMap(metadata);
        var resolved = ImportHelpers.ResolveExistingWorkspace(doc.Origin.OriginalWorkspace ?? match.OriginalWorkspace);
        var (syncStatus, existingSession) = ClassifySyncStatus(match, existingByOrigin, sessionCache);
        var hostCandidate = ToHostCandidate(
            match with
            {
                Title = doc.Origin.Title ?? match.Title,
                OriginalWorkspace = doc.Origin.OriginalWorkspace ?? match.OriginalWorkspace,
                SourceModel = doc.Origin.SourceModel ?? match.SourceModel,
                StartedUtc = doc.Origin.StartedUtc ?? match.StartedUtc,
                UpdatedUtc = doc.Origin.UpdatedUtc ?? match.UpdatedUtc,
                MessageCountEstimate = doc.Turns.Count,
            },
            resolved?.Path, resolved?.FoldedFrom, syncStatus, existingSession);

        var userCount = doc.Turns.Count(t => t.Role == PureAgentRole.User);
        var assistantCount = doc.Turns.Count(t => t.Role == PureAgentRole.Assistant);
        var toolCount = doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0);
        var imageCount = doc.Turns.Sum(t => (t.Images?.Count ?? 0) + (t.ToolCalls?.Sum(c => c.ResultImages?.Count ?? 0) ?? 0));
        var thinkingCount = doc.Turns.Count(t => !string.IsNullOrWhiteSpace(t.ReasoningContent));

        var previewMsgs = doc.Turns.Select(t => new HostImportPreviewMessage(
            Role: t.Role.ToString().ToLowerInvariant(),
            Preview: ClipPreview(t.Content),
            ToolCallCount: t.ToolCalls?.Count ?? 0,
            ImageCount: (t.Images?.Count ?? 0) + (t.ToolCalls?.Sum(c => c.ResultImages?.Count ?? 0) ?? 0),
            HasThinking: !string.IsNullOrWhiteSpace(t.ReasoningContent),
            Timestamp: t.Timestamp)).ToList();

        var head = previewMsgs.Take(3).ToArray();
        var tail = previewMsgs.Count > 3 ? previewMsgs.Skip(Math.Max(3, previewMsgs.Count - 3)).ToArray() : Array.Empty<HostImportPreviewMessage>();

        return new HostImportPreviewResult(
            Candidate: hostCandidate,
            TotalMessages: doc.Turns.Count,
            UserMessages: userCount,
            AssistantMessages: assistantCount,
            ToolCalls: toolCount,
            Images: imageCount,
            ThinkingBlocks: thinkingCount,
            SourceModel: doc.Origin.SourceModel,
            HeadMessages: head,
            TailMessages: tail,
            Warnings: doc.Warnings);
    }

    /// <summary>执行批量或定向导入。由 FumoHost（或离线单写者 CLI）调用。</summary>
    public HostImportRunResult Run(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        HostImportRunArgs args,
        Func<string, bool>? canOverwriteSession = null,
        Action<string>? onSessionMutated = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(args);

        var mode = ImportHelpers.ParseMode(args.Mode);
        var conflict = ImportHelpers.ParseConflictPolicy(args.OnConflict);
        var selectedSources = _registry.Resolve(args.Sources);
        var warnings = new List<string>();
        var candidates = DiscoverAndDedupe(layout, selectedSources, args.FromPaths, args.IncludeSubagents, warnings, cancellationToken);
        var selectedIdSet = args.SelectedIds is { Count: > 0 } ids
            ? new HashSet<string>(ids.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        var existingByOrigin = LoadOriginMap(metadata);
        var sessionCache = LoadSessionMap(metadata);
        var scopePath = args.AllProjects || selectedIdSet is not null ? null : args.ScopePath;
        var entries = new List<HostImportEntryResult>();

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selectedIdSet is not null &&
                !selectedIdSet.Contains(candidate.ExternalId) &&
                !selectedIdSet.Contains($"{candidate.SourceId}:{candidate.ExternalId}") &&
                !selectedIdSet.Contains($"{candidate.SourceId}:{candidate.ExternalId}:{candidate.BranchId}") &&
                !selectedIdSet.Contains(candidate.SourcePath))
                continue;

            var source = _registry.Find(candidate.SourceId);
            if (source is null) continue;

            entries.Add(ImportOne(
                layout, metadata, source, candidate, args, mode, conflict, scopePath,
                existingByOrigin, sessionCache, canOverwriteSession, onSessionMutated, cancellationToken));
        }

        return new HostImportRunResult(
            DryRun: args.DryRun,
            Mode: ImportHelpers.FormatMode(mode),
            OnConflict: ImportHelpers.FormatConflictPolicy(conflict),
            Imported: entries.Count(e => e.Status == "imported"),
            Updated: entries.Count(e => e.Status == "updated"),
            Skipped: entries.Count(e => e.Status == "skipped"),
            Failed: entries.Count(e => e.Status == "failed"),
            TotalBytes: entries.Sum(e => e.Bytes),
            Entries: entries);
    }

    private static HostImportEntryResult ImportOne(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        ISessionImportSource source,
        ImportedSessionCandidate candidate,
        HostImportRunArgs args,
        ImportFidelityMode mode,
        ImportConflictPolicy conflict,
        string? scopePath,
        Dictionary<(string SourceId, string ExternalId, string BranchId), SessionImportRecord> existingByOrigin,
        Dictionary<string, SessionRecord> sessionCache,
        Func<string, bool>? canOverwriteSession,
        Action<string>? onSessionMutated,
        CancellationToken cancellationToken)
    {
        ImportedSessionDocument doc;
        try
        {
            doc = source.Parse(candidate, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new HostImportEntryResult(
                candidate.SourceId, candidate.SourceBadge, candidate.SourcePath, candidate.ExternalId, candidate.BranchId,
                null, null, null, candidate.OriginalWorkspace, 0, 0, 0, candidate.SizeBytes,
                "failed", "无法解析外部会话：" + ex.Message);
        }

        var origin = doc.Origin;
        if (doc.Turns.Count == 0)
        {
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, origin.BranchId,
                null, null, null, origin.OriginalWorkspace, 0, 0, 0, origin.SizeBytes,
                "skipped", "没有可导入的对话正文", doc.Warnings.Count > 0 ? doc.Warnings : null);
        }

        var rawOriginalWorkspace = origin.OriginalWorkspace ?? candidate.OriginalWorkspace;
        if (!ImportHelpers.MatchesScope(rawOriginalWorkspace, scopePath))
        {
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, origin.BranchId ?? "",
                null, null, null, origin.OriginalWorkspace, doc.Turns.Count,
                doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                "skipped", "不在指定项目范围内（使用 --all 包含全部项目）");
        }

        var effectiveTargetWorkspace = !string.IsNullOrWhiteSpace(args.ProjectPath)
            ? args.ProjectPath
            : rawOriginalWorkspace;

        var resolved = ImportHelpers.ResolveExistingWorkspace(effectiveTargetWorkspace);
        if (resolved is null)
        {
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, origin.BranchId,
                null, null, null, origin.OriginalWorkspace, doc.Turns.Count,
                doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                "skipped", "项目目录不存在，请使用 --project 指定目标项目");
        }

        var (projectPath, foldedFrom) = resolved.Value;
        var originBranch = origin.BranchId ?? "";
        var originKey = (origin.SourceId.ToLowerInvariant(), origin.ExternalId, originBranch);
        var (syncStatus, existingSession) = ClassifySyncStatus(
            candidate with { SourceFingerprint = origin.SourceFingerprint }, existingByOrigin, sessionCache);

        // 冲突裁决
        var isUpdate = false;
        var isDuplicate = false;
        string targetSessionId;
        switch (syncStatus)
        {
            case ImportSyncStatuses.Unchanged:
                if (conflict != ImportConflictPolicy.Duplicate)
                {
                    return new HostImportEntryResult(
                        origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                        existingSession?.Id, existingSession?.Name, projectPath, origin.OriginalWorkspace,
                        doc.Turns.Count, doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                        "skipped", "已导入且源内容无变化");
                }
                isDuplicate = true;
                targetSessionId = ImportHelpers.CreateFreshSessionId();
                break;

            case ImportSyncStatuses.Updatable:
                if (conflict == ImportConflictPolicy.Skip)
                {
                    return new HostImportEntryResult(
                        origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                        existingSession?.Id, existingSession?.Name, projectPath, origin.OriginalWorkspace,
                        doc.Turns.Count, doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                        "skipped", "外部源有更新；使用 --on-conflict update 原地刷新或 duplicate 另存新会话");
                }
                if (conflict == ImportConflictPolicy.Update && existingSession is not null)
                {
                    if (canOverwriteSession is not null && !canOverwriteSession(existingSession.Id))
                    {
                        return new HostImportEntryResult(
                            origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                            existingSession.Id, existingSession.Name, projectPath, origin.OriginalWorkspace,
                            doc.Turns.Count, doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                            "skipped", "目标会话当前正在运行或已打开订阅，已跳过原地刷新");
                    }
                    isUpdate = true;
                    targetSessionId = existingSession.Id;
                }
                else
                {
                    isDuplicate = true;
                    targetSessionId = ImportHelpers.CreateFreshSessionId();
                }
                break;

            case ImportSyncStatuses.Diverged:
                if (conflict != ImportConflictPolicy.Duplicate)
                {
                    return new HostImportEntryResult(
                        origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                        existingSession?.Id, existingSession?.Name, projectPath, origin.OriginalWorkspace,
                        doc.Turns.Count, doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0), 0, origin.SizeBytes,
                        "skipped", "该导入会话已在 FuFuCode 中续聊分叉，拒绝覆盖；使用 --on-conflict duplicate 另存为新会话");
                }
                isDuplicate = true;
                targetSessionId = ImportHelpers.CreateFreshSessionId();
                break;

            default:
                targetSessionId = ImportHelpers.CreateFreshSessionId();
                break;
        }

        var sessionName = ImportHelpers.SanitizeName(origin.Title ?? doc.FirstUserText, $"{origin.SourceDisplayName} 会话");
        var toolTotal = doc.Turns.Sum(t => t.ToolCalls?.Count ?? 0);
        var imageTotal = doc.Turns.Sum(t => (t.Images?.Count ?? 0) + (t.ToolCalls?.Sum(c => c.ResultImages?.Count ?? 0) ?? 0));

        if (args.DryRun)
        {
            var status = isUpdate ? "updated" : "imported";
            var detail = foldedFrom is null ? null : "原项目目录不存在，将折叠到上级：" + foldedFrom;
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                targetSessionId, isUpdate ? existingSession?.Name ?? sessionName : sessionName,
                projectPath, origin.OriginalWorkspace, doc.Turns.Count, toolTotal, imageTotal, origin.SizeBytes,
                status, detail, doc.Warnings.Count > 0 ? doc.Warnings : null);
        }

        ProjectRecord project;
        try
        {
            project = isUpdate && existingSession is not null
                ? metadata.GetProject(existingSession.ProjectId)
                : metadata.GetOrCreateProject(projectPath);
        }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException or ArgumentException or KeyNotFoundException)
        {
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                targetSessionId, sessionName, projectPath, origin.OriginalWorkspace,
                doc.Turns.Count, toolTotal, imageTotal, origin.SizeBytes,
                "failed", "项目登记失败：" + ex.Message);
        }

        var finalFilePath = NativeSessionFactory.SessionFilePath(layout, project.Id, targetSessionId);
        var finalAssetsPath = finalFilePath + ".assets";
        var dir = Path.GetDirectoryName(finalFilePath)!;
        Directory.CreateDirectory(dir);

        var token = Guid.NewGuid().ToString("N")[..12];
        var stagingFile = finalFilePath + ".import-" + token;
        var stagingAssets = stagingFile + ".assets";
        var backupFile = finalFilePath + ".prev-" + token;
        var backupAssets = finalAssetsPath + ".prev-" + token;
        var movedBackupFile = false;
        var movedBackupAssets = false;
        var publishedFile = false;
        var publishedAssets = false;

        try
        {
            var written = ImportedSessionProjector.WriteToStaging(stagingFile, doc, project.Path, foldedFrom, mode);
            cancellationToken.ThrowIfCancellationRequested();

            if (isUpdate)
            {
                if (File.Exists(finalFilePath)) { File.Move(finalFilePath, backupFile); movedBackupFile = true; }
                if (Directory.Exists(finalAssetsPath)) { Directory.Move(finalAssetsPath, backupAssets); movedBackupAssets = true; }
            }
            else if (File.Exists(finalFilePath))
            {
                throw new IOException("目标会话文件已存在，拒绝覆盖。");
            }

            if (Directory.Exists(stagingAssets))
            {
                Directory.Move(stagingAssets, finalAssetsPath);
                publishedAssets = true;
            }
            File.Move(stagingFile, finalFilePath);
            publishedFile = true;

            SessionAdoption.WriteMarker(layout, project.Id, project.Path, required: false);

            var openedUtc = origin.UpdatedUtc ?? origin.StartedUtc ?? File.GetLastWriteTimeUtc(origin.SourcePath);
            var importRecord = new SessionImportRecord(
                SessionId: targetSessionId,
                SourceAgent: origin.SourceId,
                ExternalId: origin.ExternalId,
                BranchId: isDuplicate ? $"{originBranch}#dup-{token}" : originBranch,
                SourcePath: origin.SourcePath,
                SourceFingerprint: origin.SourceFingerprint,
                OriginalWorkspace: origin.OriginalWorkspace,
                ImportMode: ImportHelpers.FormatMode(mode),
                ImportedEventSeq: written.LastSequence,
                ImportedUtc: DateTimeOffset.UtcNow,
                SourceModel: origin.SourceModel);

            if (isUpdate)
            {
                metadata.UpdateImportedSession(targetSessionId, project.Id, finalFilePath, openedUtc, importRecord, fallbackName: sessionName);
            }
            else
            {
                metadata.RegisterImportedSession(targetSessionId, project.Id, finalFilePath, sessionName, openedUtc, importRecord);
            }

            // 提交成功后再清理旧备份。
            if (movedBackupFile) TryDeleteFile(backupFile);
            if (movedBackupAssets) TryDeleteDirectory(backupAssets);

            // 更新内存缓存，保证同批次内后续候选可见。
            if (!isDuplicate) existingByOrigin[originKey] = importRecord;
            if (metadata.TryGetSession(targetSessionId) is { } freshRow)
                sessionCache[targetSessionId] = freshRow;

            onSessionMutated?.Invoke(targetSessionId);

            var detail = foldedFrom is null ? null : "原项目目录不存在，已折叠到上级：" + foldedFrom;
            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                targetSessionId, isUpdate ? existingSession?.Name ?? sessionName : sessionName,
                project.Path, origin.OriginalWorkspace, written.MessageCount, written.ToolCallCount, written.ImageCount,
                origin.SizeBytes, isUpdate ? "updated" : "imported", detail,
                written.Warnings.Count > 0 ? written.Warnings : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 完整回滚：恢复旧文件并清除 staging 残留。
            if (publishedFile) TryDeleteFile(finalFilePath);
            if (publishedAssets) TryDeleteDirectory(finalAssetsPath);
            if (movedBackupFile && File.Exists(backupFile))
                try { File.Move(backupFile, finalFilePath); } catch { }
            if (movedBackupAssets && Directory.Exists(backupAssets))
                try { Directory.Move(backupAssets, finalAssetsPath); } catch { }
            TryDeleteFile(stagingFile);
            TryDeleteDirectory(stagingAssets);

            return new HostImportEntryResult(
                origin.SourceId, origin.SourceBadge, origin.SourcePath, origin.ExternalId, originBranch,
                targetSessionId, sessionName, project.Path, origin.OriginalWorkspace,
                doc.Turns.Count, toolTotal, imageTotal, origin.SizeBytes,
                "failed", "写入失败：" + ex.Message);
        }
    }

    private List<ImportedSessionCandidate> DiscoverAndDedupe(
        AppDataLayout layout,
        IReadOnlyList<ISessionImportSource> selectedSources,
        IReadOnlyList<string>? fromPaths,
        bool includeSubagents,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var best = new Dictionary<(string SourceId, string ExternalId, string BranchId), ImportedSessionCandidate>();

        void AddRange(ISessionImportSource source, IReadOnlyList<string>? roots)
        {
            var ctx = new ImportDiscoveryContext(layout, roots, includeSubagents);
            try
            {
                foreach (var item in source.Discover(ctx, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = (item.SourceId.ToLowerInvariant(), item.ExternalId, item.BranchId ?? "");
                    if (!best.TryGetValue(key, out var prior) || IsBetterCandidate(item, prior))
                        best[key] = item;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"扫描源 {source.DisplayName} 时跳过不可访问目录：{ex.Message}");
            }
        }

        if (fromPaths is { Count: > 0 })
        {
            foreach (var rawPath in fromPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                var full = Path.GetFullPath(rawPath);
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    warnings.Add($"指定路径不存在：{rawPath}");
                    continue;
                }
                var sniffed = selectedSources.Count == 1
                    ? selectedSources
                    : _registry.SniffSourcesForPath(full, selectedSources);
                var targets = sniffed.Count > 0 ? sniffed : selectedSources;
                foreach (var source in targets)
                    AddRange(source, [full]);
            }
        }
        else
        {
            foreach (var source in selectedSources)
                AddRange(source, null);
        }

        return best.Values.ToList();
    }

    private static bool IsBetterCandidate(ImportedSessionCandidate next, ImportedSessionCandidate prior)
    {
        if (next.SizeBytes != prior.SizeBytes) return next.SizeBytes > prior.SizeBytes;
        return (next.UpdatedUtc ?? DateTimeOffset.MinValue) > (prior.UpdatedUtc ?? DateTimeOffset.MinValue);
    }

    private static Dictionary<(string SourceId, string ExternalId, string BranchId), SessionImportRecord> LoadOriginMap(DesktopMetadataStore metadata)
    {
        var map = new Dictionary<(string, string, string), SessionImportRecord>();
        foreach (var rec in metadata.ListSessionImports())
            map[(rec.SourceAgent.ToLowerInvariant(), rec.ExternalId, rec.BranchId ?? "")] = rec;
        return map;
    }

    private static Dictionary<string, SessionRecord> LoadSessionMap(DesktopMetadataStore metadata)
    {
        var map = new Dictionary<string, SessionRecord>(StringComparer.Ordinal);
        foreach (var s in metadata.ListAllSessions())
            map[s.Id] = s;
        return map;
    }

    private static (string Status, SessionRecord? Existing) ClassifySyncStatus(
        ImportedSessionCandidate candidate,
        Dictionary<(string SourceId, string ExternalId, string BranchId), SessionImportRecord> existingByOrigin,
        Dictionary<string, SessionRecord> sessionCache)
    {
        var key = (candidate.SourceId.ToLowerInvariant(), candidate.ExternalId, candidate.BranchId ?? "");
        if (!existingByOrigin.TryGetValue(key, out var rec) || !sessionCache.TryGetValue(rec.SessionId, out var session))
            return (ImportSyncStatuses.New, null);

        if (string.Equals(rec.SourceFingerprint, candidate.SourceFingerprint, StringComparison.Ordinal))
            return (ImportSyncStatuses.Unchanged, session);

        var currentSeq = ReadLastEventSequence(session.FilePath);
        if (currentSeq is null || currentSeq > rec.ImportedEventSeq)
            return (ImportSyncStatuses.Diverged, session);

        return (ImportSyncStatuses.Updatable, session);
    }

    /// <summary>O(1) 尾部读取目标事件日志的末条 Sequence，判断用户是否已在 FuFuCode 中续聊。</summary>
    private static long? ReadLastEventSequence(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            var (_, tail, _) = ImportHelpers.ReadHeadTailLines(filePath, maxHeadBytes: 4096, maxTailBytes: 16 * 1024, maxLinesPerEnd: 10);
            for (var i = tail.Count - 1; i >= 0; i--)
            {
                try
                {
                    using var doc = JsonDocument.Parse(tail[i]);
                    if (ImportHelpers.GetInt64(doc.RootElement, "Sequence") is { } seq)
                        return seq;
                }
                catch (JsonException) { }
            }
            // 小文件可能只落在 head
            var (head, _, _) = ImportHelpers.ReadHeadTailLines(filePath, maxHeadBytes: 32 * 1024, maxTailBytes: 0, maxLinesPerEnd: 64);
            for (var i = head.Count - 1; i >= 0; i--)
            {
                try
                {
                    using var doc = JsonDocument.Parse(head[i]);
                    if (ImportHelpers.GetInt64(doc.RootElement, "Sequence") is { } seq)
                        return seq;
                }
                catch (JsonException) { }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool MatchesQuery(ImportedSessionCandidate candidate, SessionRecord? existing, string query) =>
        (candidate.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (candidate.ExternalId.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
        (candidate.OriginalWorkspace?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (candidate.SourceId.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
        (candidate.SourceModel?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
        (existing?.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);

    private static HostImportCandidate ToHostCandidate(
        ImportedSessionCandidate c,
        string? resolvedWorkspace,
        string? foldedFrom,
        string syncStatus,
        SessionRecord? existing) => new(
        SourceId: c.SourceId,
        SourceDisplayName: c.SourceDisplayName,
        SourceBadge: c.SourceBadge,
        ExternalId: c.ExternalId,
        BranchId: c.BranchId,
        SourcePath: c.SourcePath,
        Title: c.Title,
        OriginalWorkspace: c.OriginalWorkspace,
        ResolvedWorkspace: resolvedWorkspace,
        FoldedFrom: foldedFrom,
        SourceModel: c.SourceModel,
        StartedUtc: c.StartedUtc,
        UpdatedUtc: c.UpdatedUtc,
        MessageCountEstimate: c.MessageCountEstimate,
        SizeBytes: c.SizeBytes,
        IsSubagent: c.IsSubagent,
        SyncStatus: syncStatus,
        ExistingSessionId: existing?.Id,
        ExistingSessionName: existing?.Name,
        SourceFingerprint: c.SourceFingerprint);

    private static string ClipPreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 200 ? single[..200] + "…" : single;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
