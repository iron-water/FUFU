using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private FuiImportPanelState? _importState;
    private CancellationTokenSource? _importPreviewCts;
    private Task<(string Key, HostImportPreviewResult? Preview, string? Error)>? _importPreviewTask;

    private IFuiImportService? ResolveImportService()
    {
        if (_active is IFuiImportSession custom)
            return custom.ImportService;
        if ((_active as IFuiExtensionSession)?.HostClient is { } hostClient)
            return new RemoteHostFuiImportService(hostClient);
        var dataRoot = EffectiveDataRoot();
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var layout = new AppDataLayout(dataRoot);
            if (HostEndpointFile.Read(layout) is not null)
                return new RemoteHostFuiImportService(new RemoteHostClient(new RemoteSessionOptions(layout, "fui-import") { StartHost = false }));
        }
        return null;
    }

    private void RunImportCommand(string argument)
    {
        ParsedImportCommand parsed;
        try { parsed = FuiImportWorkbench.ParseArgs(argument); }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        var service = ResolveImportService();
        if (service is null)
        {
            if (parsed.Action == "sources")
                Error(FuiImportWorkbench.EmptyUnavailable);
            else
                OpenEmptyPanel("import", "会话导入", FuiImportWorkbench.EmptyUnavailable,
                    FuiOverlayKind.Imports, "Esc 关闭");
            return;
        }

        if (parsed.Action == "sources")
        {
            Begin("import-sources", async ct =>
            {
                var sources = await service.ListSourcesAsync(ct).ConfigureAwait(false);
                return new Result(Action: new(FuiImportWorkbench.FormatSourcesSummary(sources)));
            }, cancellable: true);
            return;
        }

        var state = new FuiImportPanelState
        {
            SourceFilter = parsed.SourceFilter,
            AllProjects = parsed.AllProjects || string.IsNullOrWhiteSpace(_active.Project),
            FromPath = parsed.FromPath,
            Mode = parsed.Mode,
            OnConflict = parsed.OnConflict,
            IncludeSubagents = parsed.IncludeSubagents,
            ForceCurrentProject = parsed.ForceCurrentProject,
            ProjectPath = _active.Project,
        };
        _importState = state;
        StartImportScan(service, state);
    }

    private void StartImportScan(IFuiImportService service, FuiImportPanelState state, string? selectedValue = null, string query = "")
    {
        CancelImportPreview();
        var effectiveAll = state.AllProjects || string.IsNullOrWhiteSpace(state.ProjectPath) || !string.IsNullOrWhiteSpace(state.FromPath);
        var args = new HostImportScanArgs(
            Sources: null,
            FromPaths: string.IsNullOrWhiteSpace(state.FromPath) ? null : [state.FromPath],
            ScopePath: effectiveAll ? null : state.ProjectPath,
            AllProjects: effectiveAll,
            IncludeSubagents: state.IncludeSubagents,
            IncludeUnchanged: true);

        Begin("import-scan", async ct =>
        {
            var scan = await service.ScanAsync(args, ct).ConfigureAwait(false);
            return new Result(ImportScan: scan, Query: query, SelectedValue: selectedValue);
        }, cancellable: true);
    }

    private void ApplyImportScanResult(HostImportScanResult scan, string query, string? selectedValue)
    {
        var state = _importState ??= new FuiImportPanelState { ProjectPath = _active.Project };
        state.Sources = scan.Sources;
        state.Candidates = scan.Candidates;
        state.Warnings = scan.Warnings;
        state.Previews.Clear();
        state.PreviewErrors.Clear();
        state.LoadingPreviewKey = null;

        // 保留仍存在的选中项；若自定义单文件导入且仅 1 条可导入候选，自动勾选。
        var validKeys = scan.Candidates.Select(FuiImportWorkbench.CandidateKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        state.SelectedKeys.RemoveWhere(k => !validKeys.Contains(k));
        if (!string.IsNullOrWhiteSpace(state.FromPath) && scan.Candidates.Count == 1 &&
            scan.Candidates[0].SyncStatus is "new" or "updatable")
        {
            state.SelectedKeys.Add(FuiImportWorkbench.CandidateKey(scan.Candidates[0]));
        }

        OpenImportCandidatePicker(state, query, selectedValue);
    }

    private void OpenImportCandidatePicker(FuiImportPanelState state, string query = "", string? selectedValue = null)
    {
        var choices = FuiImportWorkbench.BuildCandidateChoices(state);
        var emptyMessage = state.Candidates.Count == 0
            ? state.AllProjects
                ? "未发现任何外部会话。按 F5 刷新，或用 /import --from <路径> 指定文件/目录。"
                : "当前项目未发现外部会话。按 F2 切换到「全部项目」，或按 Tab 切换来源。"
            : $"来源「{FuiImportWorkbench.FormatSourceTabLabel(state)}」下暂无会话。按 Tab 切换来源或按 F2 切换全部项目。";

        OpenPicker(
            "import",
            FuiImportWorkbench.BuildTitle(state),
            choices,
            query: query,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: FuiImportWorkbench.CandidateFooter,
                Kind: FuiOverlayKind.Imports,
                EmptyMessage: emptyMessage),
            selectedValue: selectedValue);
        EnsureFocusedImportPreview();
    }

    private void RefreshImportPickerInPlace(bool preserveQuery = true)
    {
        if (_importState is not { } state || _picker is null || _pickerAction != "import") return;
        var selectedValue = _picker.Current?.Value;
        var query = preserveQuery ? _picker.View.Query : "";
        OpenImportCandidatePicker(state, query, selectedValue);
    }

    private bool HandleImportPickerKey(ConsoleKeyInfo key)
    {
        if (_picker is null || _pickerAction != "import" || _importState is not { } state)
            return false;

        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);

        if (key.Key == ConsoleKey.Tab && !ctrl && !alt)
        {
            state.SourceFilter = FuiImportWorkbench.NextSourceFilter(state, shift ? -1 : 1);
            _status = $"筛选来源：{FuiImportWorkbench.FormatSourceTabLabel(state)}";
            OpenImportCandidatePicker(state, _picker.View.Query);
            return true;
        }
        if (key.Key == ConsoleKey.Spacebar && !ctrl && !alt && _picker.View.Query.Length == 0)
        {
            if (_picker.Current is { } current)
            {
                if (!state.SelectedKeys.Add(current.Value))
                    state.SelectedKeys.Remove(current.Value);
                _status = state.SelectedKeys.Count > 0 ? $"已勾选 {state.SelectedKeys.Count} 条待导入" : "已清空勾选";
                RefreshImportPickerInPlace();
            }
            return true;
        }
        if (key.Key == ConsoleKey.F2 && !ctrl && !alt)
        {
            if (!string.IsNullOrWhiteSpace(state.FromPath))
            {
                _status = "自定义路径扫描不按当前项目过滤";
                Dirty = true;
                return true;
            }
            if (string.IsNullOrWhiteSpace(state.ProjectPath))
            {
                _status = "当前无活动项目路径，保持全部项目";
                Dirty = true;
                return true;
            }
            state.AllProjects = !state.AllProjects;
            var service = ResolveImportService();
            if (service is not null)
                StartImportScan(service, state, _picker.Current?.Value, _picker.View.Query);
            return true;
        }
        if (key.Key == ConsoleKey.F3 && !ctrl && !alt)
        {
            state.Mode = state.Mode == "transcript-only" ? "standard" : "transcript-only";
            _status = state.Mode == "transcript-only" ? "保真模式：仅文本纪要" : "保真模式：标准双层保真";
            RefreshImportPickerInPlace();
            return true;
        }
        if (key.Key == ConsoleKey.F4 && !ctrl && !alt)
        {
            state.OnConflict = state.OnConflict switch
            {
                "skip" => "update",
                "update" => "duplicate",
                _ => "skip",
            };
            _status = state.OnConflict switch
            {
                "update" => "冲突策略：增量更新未续聊副本",
                "duplicate" => "冲突策略：另存副本",
                _ => "冲突策略：跳过已有",
            };
            RefreshImportPickerInPlace();
            return true;
        }
        if (key.Key == ConsoleKey.F5 && !ctrl && !alt)
        {
            var service = ResolveImportService();
            if (service is not null)
                StartImportScan(service, state, _picker.Current?.Value, _picker.View.Query);
            return true;
        }
        if ((key.Key == ConsoleKey.F6 && !ctrl && !alt) ||
            (alt && !ctrl && key.Key == ConsoleKey.A))
        {
            var visibleImportable = FuiImportWorkbench.FilterCandidates(state)
                .Where(c => c.SyncStatus is "new" or "updatable")
                .Select(FuiImportWorkbench.CandidateKey)
                .ToArray();
            var allAlreadySelected = visibleImportable.Length > 0 && visibleImportable.All(k => state.SelectedKeys.Contains(k));
            if (allAlreadySelected)
            {
                foreach (var k in visibleImportable) state.SelectedKeys.Remove(k);
                _status = "已取消全选";
            }
            else
            {
                foreach (var k in visibleImportable) state.SelectedKeys.Add(k);
                _status = visibleImportable.Length > 0
                    ? $"已全选 {visibleImportable.Length} 条可导入会话"
                    : "当前列表无新增或可更新会话";
            }
            RefreshImportPickerInPlace();
            return true;
        }
        if (key.Key == ConsoleKey.F7 && !ctrl && !alt)
        {
            if (string.IsNullOrWhiteSpace(state.ProjectPath))
            {
                _status = "当前无活动项目路径";
                Dirty = true;
                return true;
            }
            state.ForceCurrentProject = !state.ForceCurrentProject;
            _status = state.ForceCurrentProject
                ? $"目标项目：统一归入 {state.ProjectPath}"
                : "目标项目：保留各自原工作区";
            RefreshImportPickerInPlace();
            return true;
        }
        return false;
    }

    private void AcceptImportChoice(FuiChoice choice)
    {
        if (_importState is not { } state) return;
        var service = ResolveImportService();
        if (service is null)
        {
            Error(FuiImportWorkbench.EmptyUnavailable);
            return;
        }

        var selectedKeys = state.SelectedKeys.Count > 0
            ? state.SelectedKeys.ToArray()
            : [choice.Value];

        var selectedCandidates = state.Candidates
            .Where(c => selectedKeys.Contains(FuiImportWorkbench.CandidateKey(c), StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (selectedCandidates.Length == 0)
        {
            Error("未选中可导入的外部会话。");
            return;
        }

        var sources = selectedCandidates.Select(c => c.SourceId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var args = new HostImportRunArgs(
            Sources: sources,
            FromPaths: string.IsNullOrWhiteSpace(state.FromPath) ? null : [state.FromPath],
            SelectedIds: selectedKeys,
            ScopePath: state.AllProjects ? null : state.ProjectPath,
            ProjectPath: state.ForceCurrentProject && !string.IsNullOrWhiteSpace(state.ProjectPath) ? state.ProjectPath : null,
            AllProjects: true,
            Mode: state.Mode,
            OnConflict: state.OnConflict,
            IncludeSubagents: state.IncludeSubagents || selectedCandidates.Any(c => c.IsSubagent),
            DryRun: false);

        CancelImportPreview();
        Begin("import-run", async ct =>
        {
            var run = await service.RunAsync(args, ct).ConfigureAwait(false);
            return new Result(ImportRun: run);
        }, cancellable: true);
    }

    private void ApplyImportRunResult(HostImportRunResult run)
    {
        var state = _importState ??= new FuiImportPanelState { ProjectPath = _active.Project };
        state.LastResult = run;
        if (run.Imported > 0 || run.Updated > 0)
        {
            state.SelectedKeys.Clear();
            _lastSessionsSidebarSnapshot = null;
        }

        var summary = $"导入完成：新增 {run.Imported} · 更新 {run.Updated} · 跳过 {run.Skipped} · 失败 {run.Failed}";
        _status = summary;
        Info(summary);

        var choices = FuiImportWorkbench.BuildResultChoices(run);
        OpenPicker(
            "import-result",
            "会话导入 · 结果",
            choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiImportWorkbench.ResultFooter,
                Kind: FuiOverlayKind.Imports));
    }

    private void AcceptImportResultChoice(FuiChoice choice)
    {
        if (choice.Value == FuiImportWorkbench.CloseResultValue)
            return;
        if (choice.Value == FuiImportWorkbench.ReturnToListValue)
        {
            var service = ResolveImportService();
            if (service is not null && _importState is { } state)
                StartImportScan(service, state);
            return;
        }
        if (choice.Value.StartsWith(FuiImportWorkbench.OpenSessionPrefix, StringComparison.Ordinal))
        {
            var sessionId = choice.Value[FuiImportWorkbench.OpenSessionPrefix.Length..];
            OpenImportedSessionInFui(sessionId);
        }
    }

    private void OpenImportedSessionInFui(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var existingTab = FindTabIndexBySessionId(sessionId);
        if (existingTab >= 0)
        {
            SwitchToTab(existingTab);
            _status = "已切换到导入会话";
            Dirty = true;
            return;
        }
        if (FuiCommands.Get("resume") is { } resumeCmd && CanRun(resumeCmd, sessionId))
        {
            Run(resumeCmd, sessionId);
            return;
        }
        if (_active is IFuiTabSession)
        {
            StartOpenTab(sessionId);
            return;
        }
        Info($"已导入会话 {sessionId}；可用 /resume {sessionId} 打开。");
    }

    private void EnsureFocusedImportPreview()
    {
        if (_picker is null || _pickerAction != "import" || _importState is not { } state) return;
        if (_picker.Current is not { } current) return;
        var key = current.Value;
        if (state.Previews.ContainsKey(key) || state.PreviewErrors.ContainsKey(key)) return;
        if (string.Equals(state.LoadingPreviewKey, key, StringComparison.OrdinalIgnoreCase) && _importPreviewTask is not null)
            return;

        var candidate = state.Candidates.FirstOrDefault(c =>
            string.Equals(FuiImportWorkbench.CandidateKey(c), key, StringComparison.OrdinalIgnoreCase));
        if (candidate is null) return;
        var service = ResolveImportService();
        if (service is null) return;

        CancelImportPreview();
        state.LoadingPreviewKey = key;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _importPreviewCts = cts;
        var args = new HostImportPreviewArgs(candidate.SourceId, candidate.SourcePath, candidate.ExternalId, candidate.BranchId);
        var wake = _wake;
        _importPreviewTask = Task.Run<(string Key, HostImportPreviewResult? Preview, string? Error)>(async () =>
        {
            try
            {
                var preview = await service.PreviewAsync(args, cts.Token).ConfigureAwait(false);
                return (key, preview, null);
            }
            catch (OperationCanceledException)
            {
                return (key, null, null);
            }
            catch (Exception ex)
            {
                return (key, null, ex.GetBaseException().Message);
            }
            finally
            {
                wake?.Invoke();
            }
        }, cts.Token);
    }

    private void PollImportPreview()
    {
        if (_importPreviewTask is not { IsCompleted: true } done) return;
        _importPreviewTask = null;
        var cts = _importPreviewCts;
        _importPreviewCts = null;
        var cancelled = cts?.IsCancellationRequested == true;
        cts?.Dispose();
        if (cancelled || _importState is not { } state) return;

        var (key, preview, error) = done.GetAwaiter().GetResult();
        if (string.Equals(state.LoadingPreviewKey, key, StringComparison.OrdinalIgnoreCase))
            state.LoadingPreviewKey = null;
        if (preview is not null)
            state.Previews[key] = preview;
        else if (!string.IsNullOrWhiteSpace(error))
            state.PreviewErrors[key] = error;

        if (_picker is not null && _pickerAction == "import")
        {
            _picker.ReplaceChoices(FuiImportWorkbench.BuildCandidateChoices(state));
            Dirty = true;
        }
    }

    private void CancelImportPreview()
    {
        if (_importPreviewCts is { } cts)
        {
            _importPreviewCts = null;
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _importPreviewTask = null;
        if (_importState is not null)
            _importState.LoadingPreviewKey = null;
    }
}
