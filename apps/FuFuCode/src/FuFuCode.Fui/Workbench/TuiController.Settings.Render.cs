namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    // 运行中以渲染器注册为准；未启用时仍能通过图表类别或命名空间找到开关。
    private static IEnumerable<FuFuCode.Core.Extensions.ExtensionStatus> DiagramExtensions(IFuiExtensionSession session) =>
        FuiExtensionsWorkbench.Statuses(session).Where(e => FuiDiagramHost.Default.HasRenderer(e.Id) ||
            e.Manifest.Category.Equals("diagram", StringComparison.OrdinalIgnoreCase) ||
            e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<FuiChoice> BuildRenderPresetChoices()
    {
        var inactiveDiagrams = 0;
        if (_active is IFuiExtensionSession extSession)
        {
            inactiveDiagrams = DiagramExtensions(extSession).Count(e => !e.IsActive);
        }
        var maxOn = FuiSettingCatalog.IsRenderMaxEnabled(_settings) && inactiveDiagrams == 0;
        var maxLabel = _job?.Id == "settings-render-ext"
            ? "◐ 一键解锁全部渲染能力  正在启用图表扩展…"
            : maxOn
                ? "● 一键解锁全部渲染能力  已全开"
                : inactiveDiagrams > 0
                    ? $"✦ 一键解锁全部渲染能力（将同步启用 {inactiveDiagrams} 项图表扩展）"
                    : "✦ 一键解锁全部渲染能力";
        return
        [
            new(RenderPresetPrefix + "max",
                maxLabel,
                "同步开启：Sixel/自动图形 + 行内高清公式 + 语义彩色公式 + TikZ 自动回退本机 TeX + 印刷标点 + 标题自动编号 + 代码行号 + OSC 8 超链接，并尝试启用已安装的图表扩展。",
                SearchText: "render max 解锁全部 渲染能力 sixel tikz typst diagram 图表 扩展"),
            new(RenderPresetPrefix + "balanced",
                "◐ 平衡推荐模式",
                "日常混排推荐：自动 Sixel + 简单行内公式走 Unicode/复杂公式走图形 + 显式颜色 + TikZ 自动回退 + 代码行号。",
                SearchText: "render balanced 平衡 默认 渲染"),
            new(RenderPresetPrefix + "minimal",
                "○ 纯文本轻量模式",
                "适合极慢 SSH 或低配终端：关闭 Sixel 图形、行内纯字符公式、单色公式、关闭标点/编号修饰。",
                SearchText: "render minimal 轻量 纯文本")
        ];
    }

    private IReadOnlyList<FuiChoice> BuildRenderExtensionAndProbeChoices()
    {
        var items = new List<FuiChoice>(4);
        var updatingDiagrams = _job?.Id == "settings-render-ext";
        if (_active is IFuiExtensionSession extSession)
        {
            var diagramExts = DiagramExtensions(extSession)
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var ext in diagramExts)
            {
                var isActive = ext.Enabled && ext.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Active;
                var statusNote = updatingDiagrams
                    ? "正在启用并加载扩展…"
                    : ext.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Failed
                        ? $"加载失败：{ext.Error}"
                        : isActive
                            ? "已安装并激活（Space/Enter/点击开关可停用）"
                            : ext.Enabled
                                ? $"已勾选启用，状态：{ext.Phase}"
                                : "已安装但未启用（Space/Enter/点击开关可立即启用）";
                items.Add(new(
                    RenderExtPrefix + ext.Id,
                    $"{ext.Manifest.Name} ({ext.Id})",
                    $"{ext.Manifest.Description}\n状态：{statusNote}",
                    SearchText: $"{ext.Id} {ext.Manifest.Name} 图表 扩展 渲染")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Toggle,
                        BoolValue: ext.Enabled && ext.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Failed,
                        SettingKey: RenderExtPrefix + ext.Id)
                });
            }
            if (diagramExts.Length == 0)
            {
                items.Add(new(
                    RenderPresetPrefix + "max",
                    "图表扩展（点击应用全开预设并重新扫描）",
                    MissingDiagramExtensionHint,
                    SearchText: "diagram 图表 扩展 安装 扫描"));
            }
        }
        var termShort = FuiDoctor.ShortTerminalLabel(_terminal, TerminalState());
        var typstReady = TypstRaster.DetectBinary() is not null ? "已就绪" : "未安装";
        var texReady = ExternalTexRaster.DetectToolchain().IsAvailable ? "已就绪" : "未安装";
        items.Add(new(
            RenderProbeDoctorValue,
            $"✚ 能力探针  {termShort} · Typst {typstReady} · TeX {texReady}",
            "点击运行完整实时 /doctor 检查 Sixel 握手、本机 Typst/TeX 工具链与全部扩展详情。\n提示：安装 typst 可解锁 ```typst/CeTZ；安装 tectonic(或xelatex)+dvisvgm 可解锁完整 TikZ T2。",
            SearchText: "probe doctor sixel typst tex 探针 诊断"));
        return items;
    }

    private IReadOnlyList<FuiChoice> StatusSegmentChoices() =>
        FuiStatusSegmentCatalog.All.Select(segment =>
        {
            var enabled = _settings.StatusSegments.Contains(segment.Id, StringComparer.Ordinal);
            return new FuiChoice(segment.Id, $"{(enabled ? "✓" : "·")} {segment.Label}",
                enabled ? "已显示" : "已隐藏")
            {
                Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: enabled,
                    ValueLabel: segment.Label, SettingKey: segment.Id)
            };
        }).ToArray();

    private void OpenStatusSegments() =>
        OpenPicker("status-segments", "设置 · 状态分段", StatusSegmentChoices(),
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true,
                Footer: "Space / 点击复选框开关分段 · Esc 返回"));

    private FuiChoice[] SidePanelTabChoices() =>
        SidebarRegistry.All.Select(tab =>
        {
            var enabled = !_settings.HiddenSidePanelTabs.Contains(tab.Id, StringComparer.OrdinalIgnoreCase);
            var sourceTag = tab.Source == FuFuCode.Core.Extensions.SidebarPanelSource.Core
                ? "核心内置"
                : $"扩展提供（{tab.ExtensionId ?? "extension"}）";
            return new FuiChoice(tab.Id, $"{(enabled ? "✓" : "·")} {tab.Icon} {tab.Title}",
                $"{(enabled ? "已加入侧栏" : "已隐藏")} · {sourceTag} · 命令 /panel {tab.Id}")
            {
                Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: enabled,
                    ValueLabel: tab.Title, SettingKey: tab.Id)
            };
        }).ToArray();

    private void OpenSidePanelTabs() =>
        OpenPicker("side-panel-tabs", "设置 · 侧栏可见页签", SidePanelTabChoices(),
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true,
                Footer: "Space / Enter / 点击复选框勾选要显示的侧栏页签 · Esc 返回"));

    private void OpenTheme()
    {
        var current = _settings.Theme;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("theme")!)
            .OrderBy(option => option.Value == current ? 0 : 1)
            .Select(option => new FuiChoice(option.Value,
                option.Value == current ? $"{option.Label} · 当前" : option.Label))
            .ToArray();
        OpenPicker("theme", "主题", choices);
    }

    private void OpenBorderColor() => OpenBorderColorPaletteDialog();

    private FuiTerminalRuntimeState TerminalState()
    {
        if (_terminalStateProvider is not null) return _terminalStateProvider();
        if (_terminalState is not null) return _terminalState;
        var codePage = Console.OutputEncoding.CodePage;
        return new(0, 0, codePage, codePage, Console.OutputEncoding.WebName,
            false, false, "未知（未连接 TerminalSurface）", TuiTheme.FromEnvironment(_settings.Theme, requestedBorderColor: _settings.BorderColor),
            _dataRoot ?? "未知",
            KeyboardProtocolMode: _settings.KeyboardProtocol,
            TerminalProgressMode: _settings.TerminalProgress);
    }

    private void OpenTerminalPanel()
    {
        var state = TerminalState();
        OpenPicker("terminal", "终端", FuiDoctor.TerminalChoices(_settings, _terminal, state,
            FuiTerminalDetector.EnvironmentDictionary()));
    }

    private void ApplyRenderPresetAndNotify(string preset, string? reopenCategory)
    {
        FuiSettings next;
        try
        {
            next = FuiSettingCatalog.ApplyRenderPreset(_settings, preset);
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        var presetLabel = preset.Trim().ToLowerInvariant() switch
        {
            "max" or "full" or "all" => "已一键解锁全部渲染能力（Sixel/自动图形 · 高清行内公式 · 语义配色 · TikZ TeX 回退 · 标点/编号/行号 · OSC 8 超链接）",
            "balanced" or "default" => "已切换为平衡推荐渲染模式",
            "minimal" or "text" or "lite" => "已切换为纯文本轻量模式",
            _ => "已应用渲染预设"
        };
        ApplySettings(next, presetLabel, preserveScroll: true);

        var isMax = preset.Trim().ToLowerInvariant() is "max" or "full" or "all";
        if (isMax && _active is IFuiExtensionSession extSession)
        {
            var listedDiagrams = DiagramExtensions(extSession).ToArray();
            var needsExtensionWork = listedDiagrams.Length == 0 ||
                listedDiagrams.Any(e => !e.Enabled || e.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Active);
            if (needsExtensionWork && _job is null)
            {
                Begin("settings-render-ext", async ct =>
                {
                    if (listedDiagrams.Length == 0)
                        await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession, "rescan", "", ct).ConfigureAwait(false);
                    var diagrams = DiagramExtensions(extSession).ToArray();
                    if (diagrams.Length == 0) return new Result(Action: new(MissingDiagramExtensionHint));
                    var targets = diagrams.Where(e => !e.Enabled || e.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Active).ToArray();
                    if (targets.Length == 0) return new Result(Action: new("已安装的图表扩展均已启用。"));
                    var activeNames = new List<string>(targets.Length);
                    var failedNotes = new List<string>();
                    foreach (var ext in targets)
                    {
                        await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession, "enable", ext.Id, ct).ConfigureAwait(false);
                        var after = FuiExtensionsWorkbench.InspectOne(extSession, ext.Id)?.Status;
                        if (after?.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Active)
                            activeNames.Add(ext.Id);
                        else
                            failedNotes.Add($"{ext.Id}({after?.Error ?? after?.Phase.ToString() ?? "未知状态"})");
                    }
                    var parts = new List<string>(2);
                    if (activeNames.Count > 0) parts.Add($"已同步启用图表扩展：{string.Join("、", activeNames)}");
                    if (failedNotes.Count > 0) parts.Add($"启用异常：{string.Join("；", failedNotes)}");
                    return new Result(Action: new(string.Join(" · ", parts)));
                }, cancellable: true);
            }
        }

        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderPresetPrefix + preset.Trim().ToLowerInvariant());
    }

    private void ToggleRenderExtension(string extensionId, string? reopenCategory)
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            Error("当前会话未挂载扩展运行时。");
            return;
        }
        var current = FuiExtensionsWorkbench.InspectOne(extSession, extensionId)?.Status;
        if (current is null)
        {
            Error($"未找到扩展：{extensionId}");
            return;
        }
        var targetEnable = !(current.Enabled && current.Phase != FuFuCode.Core.Extensions.ExtensionPhase.Failed);
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        Begin("settings-render-ext", async ct =>
        {
            var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(extSession,
                targetEnable ? "enable" : "disable", extensionId, ct).ConfigureAwait(false);
            return new Result(Action: new(notice));
        }, cancellable: true);
        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderExtPrefix + extensionId);
    }
}
