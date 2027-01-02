using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Features.Imports;

/// <summary>单条候选会话的选中与展示状态。</summary>
public sealed partial class ImportCandidateItem : ObservableObject
{
    public ImportCandidateItem(HostImportCandidate candidate)
    {
        Candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
        Key = SessionImportSettingsViewModel.CandidateKey(candidate);
    }

    public HostImportCandidate Candidate { get; }
    public string Key { get; }

    [ObservableProperty] private bool _isSelected;

    public bool IsImportable => Candidate.SyncStatus is "new" or "updatable";
    public string DisplayTitle => string.IsNullOrWhiteSpace(Candidate.Title) ? Candidate.ExternalId : Candidate.Title.Trim();
    public string SyncStatusLabel => SessionImportSettingsViewModel.FormatSyncStatus(Candidate.SyncStatus);

    public string MetaLine
    {
        get
        {
            var parts = new List<string>(5)
            {
                "[" + Candidate.SourceBadge + "]",
                SyncStatusLabel,
            };
            if ((Candidate.UpdatedUtc ?? Candidate.StartedUtc) is { } ts)
                parts.Add(SessionImportSettingsViewModel.FormatRelativeTime(ts));
            if (Candidate.MessageCountEstimate > 0)
                parts.Add($"{Candidate.MessageCountEstimate} 条");
            var ws = Candidate.ResolvedWorkspace ?? Candidate.OriginalWorkspace;
            if (!string.IsNullOrWhiteSpace(ws))
                parts.Add(ws);
            else
                parts.Add("未记录工作区");
            if (Candidate.ResolvedWorkspace is null && !string.IsNullOrWhiteSpace(Candidate.OriginalWorkspace))
                parts.Add("目录缺失");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// 设置 → 储存 → 会话导入 VM：
/// 经 <see cref="ISessionImportClient"/> 调用 FumoHost 单写者 RPC（sources / scan / preview / run），
/// 严禁在 UI 进程直接写 SQLite 或覆盖会话文件。
/// </summary>
public sealed partial class SessionImportSettingsViewModel : ObservableObject, IDisposable
{
    public const int DefaultVisibleLimit = 40;
    public const int VisiblePageStep = 40;

    private ISessionImportClient? _client;
    private Func<string?>? _activeProjectPathProvider;
    private Func<string, Task>? _openSessionAsync;
    private Action? _onSessionsImported;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _runCts;
    private bool _disposed;
    private bool _hasLoadedOnce;

    private readonly List<HostImportSourceInfo> _sources = [];
    private readonly List<ImportCandidateItem> _allCandidates = [];
    private readonly List<ImportCandidateItem> _filteredCandidates = [];
    private readonly Dictionary<string, HostImportPreviewResult> _previewCache = new(StringComparer.OrdinalIgnoreCase);

    public event Action? ViewChanged;

    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _isPreviewing;
    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private string _selectedSourceId = "auto";
    [ObservableProperty] private bool _allProjects;
    [ObservableProperty] private string _customPath = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _mode = "standard";
    [ObservableProperty] private string _onConflict = "skip";
    [ObservableProperty] private bool _includeSubagents;
    [ObservableProperty] private bool _forceCurrentProject;
    [ObservableProperty] private int _visibleLimit = DefaultVisibleLimit;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private ImportCandidateItem? _focusedCandidate;
    [ObservableProperty] private HostImportPreviewResult? _preview;
    [ObservableProperty] private string? _previewError;
    [ObservableProperty] private HostImportRunResult? _lastResult;
    [ObservableProperty] private IReadOnlyList<string> _warnings = [];

    public IReadOnlyList<HostImportSourceInfo> Sources => _sources;
    public IReadOnlyList<ImportCandidateItem> AllCandidates => _allCandidates;
    public IReadOnlyList<ImportCandidateItem> FilteredCandidates => _filteredCandidates;

    public string? ActiveProjectPath
    {
        get
        {
            var raw = _activeProjectPathProvider?.Invoke();
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('(')) return null;
            return raw;
        }
    }

    public bool HasActiveProject => ActiveProjectPath is not null;
    public bool CanOpenImportedSession => _openSessionAsync is not null;
    public bool IsBusy => IsScanning || IsImporting;
    public int SelectedCount => _allCandidates.Count(c => c.IsSelected);
    public int ImportableFilteredCount => _filteredCandidates.Count(c => c.IsImportable);
    public bool CanScan => IsAvailable && !IsBusy && !_disposed;
    public bool CanImport => IsAvailable && !IsBusy && SelectedCount > 0 && !_disposed;
    public bool HasMoreCandidates => _filteredCandidates.Count > VisibleLimit;

    public string OptionsSummary
    {
        get
        {
            var modeLabel = Mode == "transcript-only" ? "仅文本纪要" : "标准";
            var conflictLabel = OnConflict switch
            {
                "update" => "增量更新",
                "duplicate" => "另存副本",
                _ => "跳过已有",
            };
            var parts = new List<string>(4) { modeLabel, conflictLabel };
            if (IncludeSubagents) parts.Add("含子代理");
            if (ForceCurrentProject && HasActiveProject) parts.Add("归入当前项目");
            return string.Join(" · ", parts);
        }
    }

    public void Attach(
        ISessionImportClient? client,
        Func<string?>? activeProjectPathProvider,
        Func<string, Task>? openSessionAsync = null,
        Action? onSessionsImported = null)
    {
        CancelAllInFlight();
        _client = client;
        _activeProjectPathProvider = activeProjectPathProvider;
        _openSessionAsync = openSessionAsync;
        _onSessionsImported = onSessionsImported;
        _hasLoadedOnce = false;

        _sources.Clear();
        _allCandidates.Clear();
        _filteredCandidates.Clear();
        _previewCache.Clear();
        FocusedCandidate = null;
        Preview = null;
        PreviewError = null;
        LastResult = null;
        Warnings = [];
        ErrorText = null;
        VisibleLimit = DefaultVisibleLimit;
        IsAvailable = client is not null;
        if (!HasActiveProject) AllProjects = true;
        StatusText = client is null ? "当前未连接 FumoHost 服务" : string.Empty;
        RaiseStateChanged();
    }

    public Task EnsureLoadedAsync()
    {
        if (_disposed || !IsAvailable || _hasLoadedOnce || IsScanning) return Task.CompletedTask;
        return ScanAsync();
    }

    public async Task ScanAsync()
    {
        if (_disposed || _client is not { } client)
        {
            ErrorText = null;
            StatusText = "当前未连接 FumoHost 服务";
            RaiseStateChanged();
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        var ct = cts.Token;

        _previewCts?.Cancel();
        IsScanning = true;
        ErrorText = null;
        StatusText = "正在扫描外部会话…";
        RaiseStateChanged();

        var previousSelected = _allCandidates.Where(c => c.IsSelected).Select(c => c.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousFocusedKey = FocusedCandidate?.Key;

        try
        {
            var custom = CustomPath.Trim();
            IReadOnlyList<string>? fromPaths = custom.Length > 0 ? [custom] : null;
            IReadOnlyList<string>? sources = string.IsNullOrWhiteSpace(SelectedSourceId) ||
                string.Equals(SelectedSourceId, "auto", StringComparison.OrdinalIgnoreCase)
                ? null
                : [SelectedSourceId];

            var effectiveAllProjects = AllProjects || !HasActiveProject || fromPaths is not null;
            var args = new HostImportScanArgs(
                Sources: sources,
                FromPaths: fromPaths,
                ScopePath: effectiveAllProjects ? null : ActiveProjectPath,
                AllProjects: effectiveAllProjects,
                IncludeSubagents: IncludeSubagents,
                IncludeUnchanged: true);

            var scan = await client.ScanAsync(args, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed) return;

            _hasLoadedOnce = true;
            _sources.Clear();
            _sources.AddRange(scan.Sources);
            _previewCache.Clear();

            _allCandidates.Clear();
            foreach (var c in scan.Candidates)
            {
                var item = new ImportCandidateItem(c);
                if (previousSelected.Contains(item.Key))
                    item.IsSelected = true;
                item.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ImportCandidateItem.IsSelected))
                        NotifySelectionChanged();
                };
                _allCandidates.Add(item);
            }

            // 单文件自定义导入时自动勾选，减少多余点击。
            if (fromPaths is not null && _allCandidates.Count == 1 && _allCandidates[0].IsImportable)
                _allCandidates[0].IsSelected = true;

            Warnings = scan.Warnings;
            VisibleLimit = DefaultVisibleLimit;
            RebuildFilteredCandidates();

            var restoredFocus = previousFocusedKey is null
                ? null
                : _filteredCandidates.FirstOrDefault(c => string.Equals(c.Key, previousFocusedKey, StringComparison.OrdinalIgnoreCase));
            FocusedCandidate = restoredFocus;
            Preview = null;
            PreviewError = null;

            var newCount = _allCandidates.Count(c => c.Candidate.SyncStatus == "new");
            var updCount = _allCandidates.Count(c => c.Candidate.SyncStatus == "updatable");
            StatusText = _allCandidates.Count == 0
                ? "未发现匹配会话"
                : $"共 {_allCandidates.Count} 条 · 新增 {newCount} · 可更新 {updCount}";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ErrorText = ex.GetBaseException().Message;
            StatusText = "扫描失败";
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                IsScanning = false;
                RaiseStateChanged();
            }
        }

        if (FocusedCandidate is { } toPreview)
            _ = LoadPreviewAsync(toPreview);
    }

    public async Task LoadPreviewAsync(ImportCandidateItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_disposed || _client is not { } client) return;

        FocusedCandidate = item;
        PreviewError = null;
        if (_previewCache.TryGetValue(item.Key, out var cached))
        {
            Preview = cached;
            IsPreviewing = false;
            RaiseStateChanged();
            return;
        }

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var ct = cts.Token;

        Preview = null;
        IsPreviewing = true;
        RaiseStateChanged();

        try
        {
            var result = await client.PreviewAsync(new HostImportPreviewArgs(
                SourceId: item.Candidate.SourceId,
                SourcePath: item.Candidate.SourcePath,
                ExternalId: item.Candidate.ExternalId,
                BranchId: item.Candidate.BranchId), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed) return;

            _previewCache[item.Key] = result;
            if (ReferenceEquals(FocusedCandidate, item))
                Preview = result;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(FocusedCandidate, item))
                PreviewError = ex.GetBaseException().Message;
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                IsPreviewing = false;
                RaiseStateChanged();
            }
        }
    }

    public async Task RunImportAsync()
    {
        if (_disposed || _client is not { } client || IsBusy) return;
        var selected = _allCandidates.Where(c => c.IsSelected).ToArray();
        if (selected.Length == 0) return;

        _runCts?.Cancel();
        _runCts?.Dispose();
        var cts = new CancellationTokenSource();
        _runCts = cts;
        var ct = cts.Token;

        IsImporting = true;
        ErrorText = null;
        StatusText = $"正在导入 {selected.Length} 条会话…";
        RaiseStateChanged();

        try
        {
            var custom = CustomPath.Trim();
            IReadOnlyList<string>? fromPaths = custom.Length > 0 ? [custom] : null;
            var sourceIds = selected.Select(s => s.Candidate.SourceId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var selectedIds = selected.Select(s => s.Key).ToArray();
            var targetProject = ForceCurrentProject && HasActiveProject ? ActiveProjectPath : null;

            var args = new HostImportRunArgs(
                Sources: sourceIds,
                FromPaths: fromPaths,
                SelectedIds: selectedIds,
                ScopePath: AllProjects ? null : ActiveProjectPath,
                ProjectPath: targetProject,
                AllProjects: true,
                Mode: Mode,
                OnConflict: OnConflict,
                IncludeSubagents: IncludeSubagents || selected.Any(s => s.Candidate.IsSubagent),
                DryRun: false);

            var result = await client.RunAsync(args, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed) return;

            LastResult = result;
            StatusText = $"导入 {result.Imported} · 更新 {result.Updated} · 跳过 {result.Skipped} · 失败 {result.Failed}";
            if (result.Imported > 0 || result.Updated > 0)
            {
                foreach (var item in selected)
                    item.IsSelected = false;
                _onSessionsImported?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消导入";
            return;
        }
        catch (Exception ex)
        {
            ErrorText = ex.GetBaseException().Message;
            StatusText = "导入失败";
            return;
        }
        finally
        {
            if (ReferenceEquals(_runCts, cts))
            {
                IsImporting = false;
                RaiseStateChanged();
            }
        }

        // 导入结束后刷新扫描状态，确保已导入/已更新徽标与本机 SQLite 同步。
        if (!_disposed && LastResult is { } done && (done.Imported > 0 || done.Updated > 0))
            await ScanAsync().ConfigureAwait(false);
    }

    public async Task OpenImportedSessionAsync(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _openSessionAsync is null) return;
        try
        {
            await _openSessionAsync(sessionId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorText = "打开会话失败：" + ex.GetBaseException().Message;
            RaiseStateChanged();
        }
    }

    public void SelectAllImportable()
    {
        foreach (var item in _filteredCandidates)
        {
            if (item.IsImportable) item.IsSelected = true;
        }
        NotifySelectionChanged();
    }

    public void ClearSelection()
    {
        foreach (var item in _allCandidates)
            item.IsSelected = false;
        NotifySelectionChanged();
    }

    public void ShowMore()
    {
        VisibleLimit += VisiblePageStep;
        RaiseStateChanged();
    }

    public void CancelActive()
    {
        _scanCts?.Cancel();
        _runCts?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAllInFlight();
    }

    partial void OnSearchTextChanged(string value)
    {
        VisibleLimit = DefaultVisibleLimit;
        RebuildFilteredCandidates();
        RaiseStateChanged();
    }

    partial void OnModeChanged(string value) => NotifyOptionsChanged();
    partial void OnOnConflictChanged(string value) => NotifyOptionsChanged();
    partial void OnIncludeSubagentsChanged(bool value) => NotifyOptionsChanged();
    partial void OnForceCurrentProjectChanged(bool value) => NotifyOptionsChanged();

    private void NotifyOptionsChanged()
    {
        OnPropertyChanged(nameof(OptionsSummary));
        ViewChanged?.Invoke();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CanImport));
        ViewChanged?.Invoke();
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanScan));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(ImportableFilteredCount));
        OnPropertyChanged(nameof(HasMoreCandidates));
        OnPropertyChanged(nameof(HasActiveProject));
        OnPropertyChanged(nameof(OptionsSummary));
        ViewChanged?.Invoke();
    }

    private void RebuildFilteredCandidates()
    {
        _filteredCandidates.Clear();
        var term = SearchText.Trim();
        foreach (var item in _allCandidates)
        {
            if (term.Length == 0 || MatchesSearch(item, term))
                _filteredCandidates.Add(item);
        }
    }

    private static bool MatchesSearch(ImportCandidateItem item, string term)
    {
        var c = item.Candidate;
        return Contains(c.Title, term) ||
               Contains(c.OriginalWorkspace, term) ||
               Contains(c.ResolvedWorkspace, term) ||
               Contains(c.ExternalId, term) ||
               Contains(c.SourceId, term) ||
               Contains(c.SourceBadge, term) ||
               Contains(item.SyncStatusLabel, term);

        static bool Contains(string? text, string q) =>
            !string.IsNullOrWhiteSpace(text) && text.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void CancelAllInFlight()
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = null;
    }

    internal static string CandidateKey(HostImportCandidate candidate) =>
        string.IsNullOrWhiteSpace(candidate.BranchId)
            ? $"{candidate.SourceId}:{candidate.ExternalId}"
            : $"{candidate.SourceId}:{candidate.ExternalId}:{candidate.BranchId}";

    internal static string FormatSyncStatus(string status) => status.ToLowerInvariant() switch
    {
        "new" => "新",
        "updatable" => "可更新",
        "unchanged" => "已导入",
        "diverged" => "已分叉",
        _ => status,
    };

    internal static string FormatEntryStatus(string status) => status.ToLowerInvariant() switch
    {
        "imported" => "已导入",
        "updated" => "已更新",
        "skipped" => "已跳过",
        "failed" => "失败",
        _ => status,
    };

    internal static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours} 小时前";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays} 天前";
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }
}
