using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using FuFuJiii.Android.Storage;
using FuFuJiii.Core.Agent;
using Orientation = Android.Widget.Orientation;

namespace FuFuJiii.Android;

public sealed partial class MainActivity
{
    private LinearLayout _providersList = null!;
    private EditText _providerLabelInput = null!;
    private TextView _savedProviderKeyHint = null!;
    private Button _manageModelsButton = null!;
    private string? _editingProviderId;
    private bool _suppressEditorEvents;

    private View BuildModelSettings()
    {
        var body = _ui.Column();

        // 1) 已保存的提供商与模型组
        var groupsCard = _ui.Card();
        var groupHeader = _ui.Row();
        groupHeader.SetGravity(GravityFlags.CenterVertical);
        groupHeader.AddView(
            _ui.Label("提供商与模型组", 15, _ui.Colors.Ink, TypefaceStyle.Bold),
            new LinearLayout.LayoutParams(0, -2, 1));
        groupHeader.AddView(_ui.ActionButton("新建", onClick: (_, _) => ResetProviderEditor(clearStatus: true)), _ui.Wrap());
        groupHeader.AddView(_ui.ActionButton("批量导入 JSON", onClick: (_, _) => ImportMinisConfig()), _ui.Wrap(0));
        groupsCard.AddView(groupHeader, _ui.FillWidth(0, 8));

        _providersList = _ui.Column();
        groupsCard.AddView(_providersList, _ui.FillWidth());
        body.AddView(groupsCard, _ui.FillWidth(0, 12));

        // 2) 编辑 / 新增模型组
        var card = _ui.Card();
        card.AddView(_ui.Label("编辑提供商 / 模型组", 15, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 8));

        card.AddView(_ui.Label("名称（例如 Magpie / OpenAI）", 13, _ui.Colors.Muted), _ui.FillWidth(0, 4));
        _providerLabelInput = _ui.InputBox("留空自动使用协议或主机名", "");
        card.AddView(_providerLabelInput, _ui.FillWidth(0, 10));

        card.AddView(_ui.Label("接口协议", 14, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 6));
        void AddProto(ModelProtocolKind kind, string title)
        {
            var btn = _ui.ActionButton(title, primary: kind == _selectedProtocol, onClick: (_, _) => SelectProtocol(kind));
            _protocolButtons[kind] = btn;
            card.AddView(btn, _ui.FillWidth(0, 6));
        }
        AddProto(ModelProtocolKind.OpenAiCompatible, "OpenAI Chat Completions");
        AddProto(ModelProtocolKind.OpenAiResponses, "OpenAI Responses");
        AddProto(ModelProtocolKind.AnthropicMessages, "Anthropic Messages");
        AddProto(ModelProtocolKind.GoogleGemini, "Google Gemini");

        card.AddView(_ui.Label("模型端点（HTTPS 或回环 HTTP）", 13, _ui.Colors.Muted), _ui.FillWidth(8, 4));
        _endpointInput = _ui.InputBox("https://api.openai.com/v1", inputType: InputTypes.ClassText | InputTypes.TextVariationUri);
        _endpointInput.TextChanged += (_, _) =>
        {
            if (_suppressEditorEvents) return;
            ClearCredentialInput();
            UpdateModelChooser();
        };
        card.AddView(_endpointInput, _ui.FillWidth(0, 10));

        var importRow = _ui.Row();
        importRow.AddView(_ui.ActionButton("导入 JSON", onClick: (_, _) => ImportMinisConfig()), new LinearLayout.LayoutParams(0, -2, 1));
        importRow.AddView(_ui.ActionButton("刷新模型目录", onClick: RefreshModelCatalog), new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(6) });
        card.AddView(importRow, _ui.FillWidth(0, 6));

        _catalogStatus = _ui.Label("支持导入单个或数组 Minis JSON，也可填写端点后直接拉取整个模型目录。", 12.5f, _ui.Colors.Muted);
        card.AddView(_catalogStatus, _ui.FillWidth(0, 6));

        _manageModelsButton = _ui.ActionButton("管理模型组（0/0）", onClick: (_, _) => ManageEditorModels());
        card.AddView(_manageModelsButton, _ui.FillWidth(0, 6));

        card.AddView(_ui.Label("默认激活模型 ID", 13, _ui.Colors.Muted), _ui.FillWidth(0, 4));
        _modelIdInput = _ui.InputBox("gpt-4o-mini / claude-sonnet-4-5", "");
        card.AddView(_modelIdInput, _ui.FillWidth(0, 10));

        _chooseModelButton = _ui.ActionButton("从目录选择默认模型", onClick: (_, _) => ChooseModel());
        card.AddView(_chooseModelButton, _ui.FillWidth(0, 6));

        _appendV1Box = new CheckBox(this)
        {
            Text = "端点后自动补 /v1（Minis 的 appendV1Suffix）",
            Checked = false,
        };
        _appendV1Box.SetTextColor(_ui.Colors.Ink);
        _appendV1Box.SetTextSize(ComplexUnitType.Sp, 13f);
        _appendV1Box.CheckedChange += (_, _) =>
        {
            if (!_suppressEditorEvents) UpdateModelChooser();
        };
        card.AddView(_appendV1Box, _ui.FillWidth(0, 6));

        card.AddView(_ui.Label("API 密钥", 13, _ui.Colors.Muted), _ui.FillWidth(0, 4));
        _apiKeyInput = _ui.InputBox("填写 API 密钥", "", InputTypes.ClassText | InputTypes.TextVariationPassword);
        _apiKeyInput.ImportantForAutofill = ImportantForAutofill.No;
        _apiKeyInput.SaveEnabled = false;
        card.AddView(_apiKeyInput, _ui.FillWidth(0, 4));

        _savedProviderKeyHint = _ui.Label("", 12, _ui.Colors.Mint);
        _savedProviderKeyHint.Visibility = ViewStates.Gone;
        card.AddView(_savedProviderKeyHint, _ui.FillWidth(0, 6));

        _rememberKeyBox = new CheckBox(this)
        {
            Text = "在本机加密保存此提供商密钥",
            Checked = false,
        };
        _rememberKeyBox.SetTextColor(_ui.Colors.Ink);
        _rememberKeyBox.SetTextSize(ComplexUnitType.Sp, 13f);
        card.AddView(_rememberKeyBox, _ui.FillWidth(0, 10));

        if (_host.Tailscale.Available)
        {
            _tailscaleModelBox = new CheckBox(this) { Text = "经由应用内 Tailscale 连接模型" };
            _tailscaleModelBox.SetTextColor(_ui.Colors.Ink);
            _tailscaleModelBox.SetTextSize(ComplexUnitType.Sp, 13f);
            card.AddView(_tailscaleModelBox, _ui.FillWidth(0, 10));
        }

        card.AddView(_ui.ActionButton("保存并启用此模型组", primary: true, onClick: OnConnectModel), _ui.FillWidth(0, 6));
        card.AddView(_ui.ActionButton("仅保存模型组（不切换）", onClick: OnSaveProviderOnly), _ui.FillWidth(0, 6));
        card.AddView(_ui.ActionButton("切回离线验证", onClick: async (_, _) =>
        {
            if (ModelChangeBlocked()) return;
            try
            {
                await Agent.DeactivateAsync();
                if (_destroyed) return;
                _settingsStatus.Text = "已切回离线验证模式（已保存的模型组保留）。";
                RenderProviderGroups();
                SwitchPage(Page.Chat);
            }
            catch (Exception ex) { if (!_destroyed) _settingsStatus.Text = $"切换失败（{ex.GetType().Name}）。"; }
        }), _ui.FillWidth(0, 10));

        _settingsStatus = _ui.Label("", 12.5f, _ui.Colors.Mint);
        card.AddView(_settingsStatus, _ui.FillWidth());
        body.AddView(card);
        return body;
    }

    private View BuildCredentialSettings()
    {
        var card = _ui.Card();
        _savedKeyStatus = _ui.Label("", 14, _ui.Colors.Muted);
        card.AddView(_savedKeyStatus, _ui.FillWidth(0, 10));
        UpdateSavedKeyStatus();
        card.AddView(_ui.ActionButton("清除所有本机保存的密钥", danger: true, onClick: (_, _) =>
        {
            if (ModelChangeBlocked()) return;
            try
            {
                _host.SecretStore.ForgetAllApiKeys();
                _apiKeyInput.Text = "";
                _rememberKeyBox.Checked = false;
                UpdateSavedKeyStatus();
                UpdateSavedProviderKeyHint();
                RenderProviderGroups();
            }
            catch (Exception ex)
            {
                _savedKeyStatus.Text = $"清除密钥失败 · {ex.Message}";
            }
        }), _ui.FillWidth());
        return card;
    }

    private void UpdateSavedKeyStatus()
    {
        if (_savedKeyStatus is null)
            return;
        var count = _host.SecretStore.CountSavedProviderKeys();
        _savedKeyStatus.Text = count == 0
            ? (string.IsNullOrEmpty(_host.SecretStore.ReadApiKey()) ? "没有本机保存的 API 密钥。" : "已加密保存 1 个旧版 API 密钥。")
            : $"已通过 Android Keystore 加密保存 {count} 组提供商密钥。";
    }

    private void UpdateSavedProviderKeyHint()
    {
        if (_savedProviderKeyHint is null) return;
        var hasSaved = _editingProviderId is not null && _host.SecretStore.HasProviderApiKey(_editingProviderId);
        _savedProviderKeyHint.Visibility = hasSaved ? ViewStates.Visible : ViewStates.Gone;
        if (hasSaved)
            _savedProviderKeyHint.Text = "此提供商已加密保存密钥；留空保存会保留原密钥。";
    }

    private void ClearCredentialInput()
    {
        // A credential restored for one provider must not follow edits to its destination.
        if (_apiKeyInput is null) return;
        if (!string.IsNullOrEmpty(_apiKeyInput.Text))
            _apiKeyInput.Text = "";
        _rememberKeyBox.Checked = false;
        if (_editingProviderId is not null)
        {
            _editingProviderId = null;
            UpdateSavedProviderKeyHint();
        }
    }

    private void SelectProtocol(ModelProtocolKind kind)
    {
        if (!_suppressEditorEvents && kind != _selectedProtocol) ClearCredentialInput();
        _selectedProtocol = kind;
        _appendV1Box.Enabled = kind != ModelProtocolKind.GoogleGemini;
        if (!_appendV1Box.Enabled) _appendV1Box.Checked = false;
        foreach (var (k, btn) in _protocolButtons)
        {
            var active = k == kind;
            btn.Background = _ui.Pill(active ? _ui.Colors.Mint : _ui.Colors.AccentSoft, 99);
            btn.SetTextColor(active ? _ui.Colors.MintDark : _ui.Colors.Ink);
        }
        _endpointInput.Hint = kind switch
        {
            ModelProtocolKind.GoogleGemini => "https://generativelanguage.googleapis.com/v1beta",
            ModelProtocolKind.AnthropicMessages => "https://api.anthropic.com",
            ModelProtocolKind.OpenAiResponses => "https://api.openai.com/v1",
            _ => "https://api.openai.com/v1",
        };
        UpdateModelChooser();
    }

    private string ModelEndpointInput => string.IsNullOrWhiteSpace(_endpointInput.Text)
        ? _endpointInput.Hint ?? ""
        : _endpointInput.Text.Trim();

    private void ResetProviderEditor(bool clearStatus = false)
    {
        _suppressEditorEvents = true;
        try
        {
            _editingProviderId = null;
            _providerLabel = "手动配置";
            _providerLabelInput.Text = "";
            SelectProtocol(ModelProtocolKind.OpenAiCompatible);
            _appendV1Box.Checked = false;
            _endpointInput.Text = "";
            _modelIdInput.Text = "";
            _modelCatalog = [];
            _catalogEndpoint = null;
            _apiKeyInput.Text = "";
            _rememberKeyBox.Checked = false;
            if (_tailscaleModelBox is not null) _tailscaleModelBox.Checked = false;
            UpdateModelChooser();
            UpdateSavedProviderKeyHint();
            if (clearStatus)
            {
                _catalogStatus.Text = "填写端点并刷新目录，或导入 Minis JSON。";
                _settingsStatus.Text = "";
            }
        }
        finally { _suppressEditorEvents = false; }
    }

    private void LoadProviderIntoEditor(StoredModelProvider provider, string? selectedModelId = null)
    {
        _suppressEditorEvents = true;
        try
        {
            _editingProviderId = provider.Id;
            _providerLabel = provider.Label;
            _providerLabelInput.Text = provider.Label;
            SelectProtocol(provider.Protocol);
            _appendV1Box.Checked = provider.Protocol != ModelProtocolKind.GoogleGemini && provider.AppendV1Suffix;
            _endpointInput.Text = provider.Endpoint;
            if (_tailscaleModelBox is not null) _tailscaleModelBox.Checked = provider.RouteThroughTailscale;
            _modelCatalog = provider.Models ?? [];
            _catalogEndpoint = SafeNormalizeEffective(provider.Endpoint, _appendV1Box.Checked);
            _catalogProtocol = provider.Protocol;
            _modelIdInput.Text = selectedModelId
                ?? provider.VisibleModels.FirstOrDefault()?.ModelId
                ?? _modelCatalog.FirstOrDefault()?.ModelId
                ?? "";
            _apiKeyInput.Text = "";
            _rememberKeyBox.Checked = _host.SecretStore.HasProviderApiKey(provider.Id);
            UpdateModelChooser();
            UpdateSavedProviderKeyHint();
            _catalogStatus.Text = $"{provider.Label} · 已启用 {provider.VisibleModels.Count}/{_modelCatalog.Count} 个模型";
        }
        finally { _suppressEditorEvents = false; }
    }

    private static string? SafeNormalizeEffective(string endpoint, bool appendV1)
    {
        try { return FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpoint, appendV1); }
        catch (ArgumentException) { return null; }
    }

    private static string ProtocolShortName(ModelProtocolKind protocol) => protocol switch
    {
        ModelProtocolKind.OpenAiCompatible => "OpenAI",
        ModelProtocolKind.OpenAiResponses => "Responses",
        ModelProtocolKind.AnthropicMessages => "Anthropic",
        ModelProtocolKind.GoogleGemini => "Gemini",
        _ => "API",
    };

    private string DeriveProviderLabel(string endpoint)
    {
        var explicitLabel = _providerLabelInput.Text?.Trim();
        if (!string.IsNullOrEmpty(explicitLabel)) return explicitLabel;
        if (!string.IsNullOrWhiteSpace(_providerLabel) && _providerLabel != "手动配置") return _providerLabel;
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return uri.Host;
        return ProtocolShortName(_selectedProtocol);
    }

    private void RenderProviderGroups()
    {
        if (_providersList is null) return;
        _providersList.RemoveAllViews();
        var catalog = _host.SecretStore.ReadCatalog();
        if (catalog.Providers.Count == 0)
        {
            _providersList.AddView(
                _ui.Label("尚未保存任何模型组。可点右上角「批量导入 JSON」，或在下方填端点后拉取目录保存。", 12.5f, _ui.Colors.Muted),
                _ui.FillWidth());
            return;
        }

        foreach (var provider in catalog.Providers)
        {
            var isActive = string.Equals(catalog.ActiveProviderId, provider.Id, StringComparison.Ordinal);
            var hasKey = _host.SecretStore.HasProviderApiKey(provider.Id);
            var box = _ui.Column();
            box.Background = _ui.Pill(
                isActive ? _ui.Colors.AccentSoft : _ui.Colors.SurfaceElevated,
                16,
                isActive ? _ui.Colors.Mint : _ui.Colors.Hairline);
            box.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));

            var titleRow = _ui.Row();
            titleRow.SetGravity(GravityFlags.CenterVertical);
            var badge = isActive ? "当前 · " : "";
            var title = _ui.Label($"{badge}{provider.Label}", 14.5f, _ui.Colors.Ink, TypefaceStyle.Bold);
            titleRow.AddView(title, new LinearLayout.LayoutParams(0, -2, 1));
            var tailscaleTag = provider.RouteThroughTailscale ? " · Tailscale" : "";
            var keyTag = hasKey ? " · 已存密钥" : provider.RequiresKey ? " · 缺密钥" : "";
            titleRow.AddView(_ui.Label(
                $"{ProtocolShortName(provider.Protocol)}{tailscaleTag}{keyTag}",
                11.5f, isActive ? _ui.Colors.Mint : _ui.Colors.Muted));
            box.AddView(titleRow, _ui.FillWidth(0, 2));

            var subtitle = isActive && !string.IsNullOrWhiteSpace(catalog.ActiveModelId)
                ? $"使用中：{catalog.ActiveModelId} · 可用 {provider.VisibleModels.Count}/{provider.Models.Count} 个模型"
                : $"可用 {provider.VisibleModels.Count}/{provider.Models.Count} 个模型 · {provider.Endpoint}";
            var sub = _ui.Label(subtitle, 12f, _ui.Colors.Muted);
            sub.SetSingleLine(true);
            sub.Ellipsize = TextUtils.TruncateAt.Middle;
            box.AddView(sub, _ui.FillWidth(0, 8));

            var actions = _ui.Row();
            actions.AddView(_ui.ActionButton("切换模型", primary: isActive, onClick: (_, _) => ShowProviderModelPicker(provider)),
                new LinearLayout.LayoutParams(0, -2, 1));
            actions.AddView(_ui.ActionButton("模型组", onClick: (_, _) => ManageSavedProviderModels(provider)),
                new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(6) });
            actions.AddView(_ui.ActionButton("编辑", onClick: (_, _) => LoadProviderIntoEditor(provider)),
                new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(6) });
            actions.AddView(_ui.ActionButton("删除", danger: true, onClick: (_, _) => ConfirmDeleteProvider(provider)),
                new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(6) });
            box.AddView(actions, _ui.FillWidth());

            _providersList.AddView(box, _ui.FillWidth(0, 8));
        }
    }

    private void ConfirmDeleteProvider(StoredModelProvider provider)
    {
        if (ModelChangeBlocked()) return;
        new AlertDialog.Builder(this)!
            .SetTitle($"删除「{provider.Label}」？")!
            .SetMessage("会同时删除该提供商在本机保存的加密密钥与模型列表。")!
            .SetPositiveButton("删除", async (_, _) =>
            {
                try
                {
                    var wasActive = string.Equals(Agent.ActiveProviderId, provider.Id, StringComparison.Ordinal);
                    _host.SecretStore.DeleteProvider(provider.Id);
                    if (wasActive) await Agent.DeactivateAsync();
                    if (_editingProviderId == provider.Id) ResetProviderEditor();
                    if (!_destroyed)
                    {
                        RenderProviderGroups();
                        UpdateSavedKeyStatus();
                        _settingsStatus.Text = $"已删除「{provider.Label}」。";
                    }
                }
                catch (Exception ex)
                {
                    if (!_destroyed) _settingsStatus.Text = $"删除失败：{ex.Message}";
                }
            })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private void ShowProviderModelPicker(StoredModelProvider provider)
    {
        if (ModelChangeBlocked()) return;
        var models = provider.VisibleModels;
        if (models.Count == 0)
        {
            _settingsStatus.Text = $"「{provider.Label}」当前没有启用的模型，请先点「模型组」勾选。";
            return;
        }
        var labels = models.Select(m =>
            string.Equals(m.DisplayName, m.ModelId, StringComparison.Ordinal) ? m.ModelId : $"{m.DisplayName}\n{m.ModelId}").ToArray();
        new AlertDialog.Builder(this)!
            .SetTitle($"{provider.Label} · 选择模型")!
            .SetItems(labels, async (_, args) =>
            {
                await SwitchToProviderModelWithUiAsync(provider, models[args.Which].ModelId, navigateToChat: true);
            })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private void ShowQuickModelSwitcher()
    {
        if (_composerTarget.Host is not null || ModelChangeBlocked()) return;
        var catalog = _host.SecretStore.ReadCatalog();
        var items = new List<(StoredModelProvider? Provider, string? ModelId, string Label)>();
        foreach (var provider in catalog.Providers)
        {
            foreach (var model in provider.VisibleModels)
            {
                var active = string.Equals(catalog.ActiveProviderId, provider.Id, StringComparison.Ordinal)
                    && string.Equals(catalog.ActiveModelId, model.ModelId, StringComparison.Ordinal);
                var mark = active ? "● " : "";
                items.Add((provider, model.ModelId, $"{mark}[{provider.Label}] {model.DisplayName}"));
            }
        }
        items.Add((null, null, "离线验证模式"));
        new AlertDialog.Builder(this)!
            .SetTitle("切换模型")!
            .SetItems(items.Select(i => i.Label).ToArray(), async (_, args) =>
            {
                var choice = items[args.Which];
                if (choice.Provider is null)
                {
                    try
                    {
                        await Agent.DeactivateAsync();
                        if (!_destroyed) RenderChat();
                    }
                    catch (Exception ex) { Toast.MakeText(this, $"切换失败：{ex.Message}", ToastLength.Long)?.Show(); }
                }
                else
                {
                    await SwitchToProviderModelWithUiAsync(choice.Provider, choice.ModelId!, navigateToChat: false);
                }
            })!
            .SetNeutralButton("管理模型组", (_, _) =>
            {
                SwitchPage(Page.Settings);
                _settings.Restore("ModelConnection");
            })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private async Task SwitchToProviderModelWithUiAsync(StoredModelProvider provider, string modelId, bool navigateToChat)
    {
        if (ModelChangeBlocked()) return;
        _applyingModel = true;
        try
        {
            await Agent.SwitchToProviderModelAsync(provider.Id, modelId);
            if (_destroyed) return;
            _settingsStatus.Text = $"已切换：{provider.Label} · {modelId}";
            RenderProviderGroups();
            if (navigateToChat) SwitchPage(Page.Chat);
            else RenderChat();
        }
        catch (Exception ex)
        {
            var msg = $"无法切换模型：{ex.Message}";
            if (!_destroyed)
            {
                _settingsStatus.Text = msg;
                Toast.MakeText(this, msg, ToastLength.Long)?.Show();
            }
        }
        finally { _applyingModel = false; }
    }

    private void ManageSavedProviderModels(StoredModelProvider provider)
    {
        if (provider.Models.Count == 0)
        {
            _settingsStatus.Text = $"「{provider.Label}」尚无目录，请先点「编辑」并刷新模型目录。";
            return;
        }
        ShowMultiSelectModelsDialog($"管理「{provider.Label}」的模型", provider.Models, updated =>
        {
            _host.SecretStore.SaveProvider(provider with { Models = updated }, newKeyToRemember: null, preserveExistingKey: true);
            if (_editingProviderId == provider.Id)
            {
                _modelCatalog = updated;
                UpdateModelChooser();
            }
            RenderProviderGroups();
            var visible = updated.Count(m => !m.IsHidden);
            _settingsStatus.Text = $"已更新「{provider.Label}」：启用 {visible}/{updated.Count} 个模型。";
        });
    }

    private void ManageEditorModels()
    {
        if (_modelCatalog.Count == 0)
        {
            _catalogStatus.Text = "请先点「刷新模型目录」或「导入 JSON」。";
            return;
        }
        ShowMultiSelectModelsDialog("勾选启用的模型", _modelCatalog, updated =>
        {
            _modelCatalog = updated;
            var visible = updated.Where(m => !m.IsHidden).ToArray();
            if (string.IsNullOrWhiteSpace(_modelIdInput.Text) && visible.Length > 0)
                _modelIdInput.Text = visible[0].ModelId;
            UpdateModelChooser();
            _catalogStatus.Text = $"已勾选启用 {visible.Length}/{updated.Count} 个模型。";
        });
    }

    private void ShowMultiSelectModelsDialog(
        string title,
        IReadOnlyList<MinisModelEntry> models,
        Action<IReadOnlyList<MinisModelEntry>> onApply)
    {
        var checkedItems = models.Select(m => !m.IsHidden).ToArray();
        var labels = models.Select(m =>
            string.Equals(m.DisplayName, m.ModelId, StringComparison.Ordinal) ? m.ModelId : $"{m.DisplayName} ({m.ModelId})").ToArray();

        var dialog = new AlertDialog.Builder(this)!
            .SetTitle(title)!
            .SetMultiChoiceItems(labels, checkedItems, (_, args) => checkedItems[args.Which] = args.IsChecked)!
            .SetPositiveButton("保存勾选", (_, _) =>
            {
                var updated = models.Select((m, i) => m with { IsHidden = !checkedItems[i] }).ToArray();
                onApply(updated);
            })!
            .SetNeutralButton("全选 / 全不选", (_, _) => { })!
            .SetNegativeButton("取消", (_, _) => { })!
            .Create()!;
        dialog.Show();
        var toggleBtn = dialog.GetButton((int)DialogButtonType.Neutral);
        if (toggleBtn is not null)
        {
            toggleBtn.Click += (_, _) =>
            {
                var selectAll = checkedItems.Any(c => !c);
                var listView = dialog.ListView;
                for (var i = 0; i < checkedItems.Length; i++)
                {
                    checkedItems[i] = selectAll;
                    listView?.SetItemChecked(i, selectAll);
                }
            };
        }
    }

    private StoredModelProvider BuildProviderFromEditor(out string effectiveEndpoint, out string modelId, out string inputKey, out string? existingKey)
    {
        var endpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput);
        effectiveEndpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpoint, _appendV1Box.Checked);
        var selectedModel = _modelIdInput.Text?.Trim() ?? "";
        inputKey = _apiKeyInput.Text?.Trim() ?? "";
        existingKey = _editingProviderId is not null ? _host.SecretStore.ReadProviderApiKey(_editingProviderId) : null;

        var models = CatalogMatches(effectiveEndpoint) ? _modelCatalog.ToList() : [];
        if (selectedModel.Length > 0 && !models.Any(m => string.Equals(m.ModelId, selectedModel, StringComparison.Ordinal)))
            models.Insert(0, new MinisModelEntry(selectedModel, selectedModel, false));
        if (selectedModel.Length == 0)
            selectedModel = models.FirstOrDefault(m => !m.IsHidden)?.ModelId ?? models.FirstOrDefault()?.ModelId ?? "";
        modelId = selectedModel;

        var requiresKey = inputKey.Length > 0 || !string.IsNullOrEmpty(existingKey);
        return new StoredModelProvider(
            _editingProviderId ?? AndroidSecretStore.NewProviderId(),
            DeriveProviderLabel(endpoint),
            endpoint,
            _selectedProtocol,
            _selectedProtocol != ModelProtocolKind.GoogleGemini && _appendV1Box.Checked,
            _tailscaleModelBox?.Checked == true,
            requiresKey,
            models);
    }

    private async void OnSaveProviderOnly(object? sender, EventArgs e)
    {
        if (ModelChangeBlocked()) return;
        try
        {
            var provider = BuildProviderFromEditor(out _, out _, out var inputKey, out _);
            if (provider.Models.Count == 0)
            {
                _settingsStatus.Text = "请先刷新模型目录，或填写至少一个默认模型 ID。";
                return;
            }
            var remember = _rememberKeyBox.Checked;
            var saved = _host.SecretStore.SaveProvider(
                provider,
                newKeyToRemember: remember && inputKey.Length > 0 ? inputKey : null,
                preserveExistingKey: inputKey.Length == 0);
            _editingProviderId = saved.Id;
            _providerLabel = saved.Label;
            _modelCatalog = saved.Models;
            _catalogEndpoint = SafeNormalizeEffective(saved.Endpoint, saved.AppendV1Suffix);
            _catalogProtocol = saved.Protocol;
            RenderProviderGroups();
            UpdateSavedKeyStatus();
            UpdateSavedProviderKeyHint();
            UpdateModelChooser();
            _settingsStatus.Text = $"已保存模型组「{saved.Label}」（{saved.VisibleModels.Count}/{saved.Models.Count} 个可用）。";
        }
        catch (Exception ex)
        {
            _settingsStatus.Text = ex.Message;
        }
    }

    private async void OnConnectModel(object? sender, EventArgs e)
    {
        if (ModelChangeBlocked()) return;
        try
        {
            var provider = BuildProviderFromEditor(out _, out var modelId, out var inputKey, out var existingKey);
            if (modelId.Length == 0)
            {
                _settingsStatus.Text = "请填写 HTTPS 或本机回环端点及默认模型 ID，或先刷新目录。";
                return;
            }

            var effectiveKey = inputKey.Length > 0 ? inputKey : (existingKey ?? "");
            var remember = _rememberKeyBox.Checked;
            var saved = _host.SecretStore.SaveProvider(
                provider,
                newKeyToRemember: remember && inputKey.Length > 0 ? inputKey : null,
                preserveExistingKey: inputKey.Length == 0);
            _editingProviderId = saved.Id;
            _providerLabel = saved.Label;
            _modelCatalog = saved.Models;
            _catalogEndpoint = SafeNormalizeEffective(saved.Endpoint, saved.AppendV1Suffix);
            _catalogProtocol = saved.Protocol;

            var connection = AndroidSecretStore.ToConnection(saved, modelId, active: true);
            _applyingModel = true;
            try
            {
                await Agent.ConnectAsync(
                    connection, effectiveKey, save: false, rememberKey: false,
                    providerId: saved.Id, providerLabel: saved.Label,
                    persistActiveSelection: true);
                if (_destroyed) return;
                RenderProviderGroups();
                UpdateSavedKeyStatus();
                UpdateSavedProviderKeyHint();
                UpdateModelChooser();
                _settingsStatus.Text = $"当前使用 {saved.Label} · {modelId}";
                SwitchPage(Page.Chat);
            }
            catch (Exception ex)
            {
                if (!_destroyed) _settingsStatus.Text = $"无法启用模型（{ex.GetType().Name}），请检查连接配置。";
            }
            finally { _applyingModel = false; }
        }
        catch (ArgumentException ex)
        {
            _settingsStatus.Text = ex.Message;
        }
    }

    private void ImportMinisConfig()
    {
        if (ModelChangeBlocked()) return;
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/json", "application/octet-stream", "text/plain" });
        try
        {
            StartActivityForResult(intent, ImportMinisConfigRequestCode);
        }
        catch (ActivityNotFoundException)
        {
            _catalogStatus.Text = "此设备没有可用的文件选择器。";
        }
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != ImportMinisConfigRequestCode || resultCode != Result.Ok || data?.Data is null || ModelChangeBlocked())
            return;
        var uri = data.Data;
        var token = _activityLifetime.Token;
        _applyingModel = true;
        try
        {
            var configs = await Task.Run(async () =>
            {
                using var stream = ContentResolver?.OpenInputStream(uri)
                    ?? throw new IOException("无法读取所选文件。");
                using var reader = new StreamReader(stream);
                var json = await reader.ReadToEndAsync(token);
                return MinisProviderConfigParser.ParseMany(json);
            }, token);
            if (_destroyed) return;
            if (configs.Count == 1)
                ApplySingleMinisConfig(configs[0]);
            else
                PromptBatchImport(configs);
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                _catalogStatus.Text = $"Minis 配置导入失败：{ex.Message}";
        }
        finally
        {
            _applyingModel = false;
        }
    }

    private void ApplySingleMinisConfig(MinisProviderConfig config)
    {
        _suppressEditorEvents = true;
        try
        {
            _editingProviderId = null;
            SelectProtocol(config.Protocol);
            _providerLabel = config.Label;
            _providerLabelInput.Text = config.Label;
            _appendV1Box.Checked = config.AppendV1Suffix;
            _endpointInput.Text = config.CustomBaseUrl ?? config.EffectiveBaseUrl;
            _catalogEndpoint = config.EffectiveBaseUrl;
            _catalogProtocol = config.Protocol;
            _modelCatalog = config.Models;
            _modelIdInput.Text = _modelCatalog.FirstOrDefault(model => !model.IsHidden)?.ModelId ?? "";
            _apiKeyInput.Text = config.ApiKey ?? "";
            _rememberKeyBox.Checked = false;
            UpdateModelChooser();
            UpdateSavedProviderKeyHint();
            _catalogStatus.Text = $"{config.Label} · 已导入 {_modelCatalog.Count(m => !m.IsHidden)}/{_modelCatalog.Count} 个模型（点「保存并启用」入库）";
        }
        finally { _suppressEditorEvents = false; }
    }

    private void PromptBatchImport(IReadOnlyList<MinisProviderConfig> configs)
    {
        var keyCount = configs.Count(c => !string.IsNullOrEmpty(c.ApiKey));
        var modelTotal = configs.Sum(c => c.Models.Count(m => !m.IsHidden));
        void Commit(bool saveKeys)
        {
            var routeTailscale = _tailscaleModelBox?.Checked == true;
            StoredModelProvider? last = null;
            foreach (var config in configs)
            {
                var endpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(config.CustomBaseUrl ?? config.EffectiveBaseUrl);
                var provider = new StoredModelProvider(
                    AndroidSecretStore.NewProviderId(),
                    config.Label,
                    endpoint,
                    config.Protocol,
                    config.AppendV1Suffix,
                    routeTailscale,
                    !string.IsNullOrEmpty(config.ApiKey),
                    config.Models);
                last = _host.SecretStore.SaveProvider(
                    provider,
                    newKeyToRemember: saveKeys && !string.IsNullOrEmpty(config.ApiKey) ? config.ApiKey : null,
                    preserveExistingKey: false);
            }
            if (last is not null) LoadProviderIntoEditor(last);
            RenderProviderGroups();
            UpdateSavedKeyStatus();
            _catalogStatus.Text = $"已批量导入 {configs.Count} 组提供商，共 {modelTotal} 个可用模型。";
            _settingsStatus.Text = saveKeys
                ? $"已导入 {configs.Count} 组并加密保存密钥。"
                : $"已导入 {configs.Count} 组（未保存密钥，使用前请编辑补填）。";
        }

        if (keyCount == 0)
        {
            Commit(saveKeys: false);
            return;
        }
        new AlertDialog.Builder(this)!
            .SetTitle($"批量导入 {configs.Count} 组提供商")!
            .SetMessage($"文件中含 {modelTotal} 个可用模型与 {keyCount} 个 API 密钥。是否使用 Android Keystore 加密保存导入的密钥？")!
            .SetPositiveButton("加密保存并导入", (_, _) => Commit(saveKeys: true))!
            .SetNeutralButton("仅导入列表", (_, _) => Commit(saveKeys: false))!
            .SetNegativeButton("取消", (_, _) => { })!
            .Show();
    }

    private async void RefreshModelCatalog(object? sender, EventArgs e)
    {
        if (ModelChangeBlocked())
            return;
        _applyingModel = true;
        try
        {
            var endpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked);
            var key = _apiKeyInput.Text?.Trim();
            if (string.IsNullOrEmpty(key) && _editingProviderId is not null)
                key = _host.SecretStore.ReadProviderApiKey(_editingProviderId);
            var protocol = _selectedProtocol;
            var token = _activityLifetime.Token;
            var proxy = _tailscaleModelBox?.Checked == true ? await _host.Tailscale.CreateModelProxyAsync() : null;
            var catalog = await FuFuJiiiModelClientFactory.FetchModelsAsync(protocol, endpoint, key, proxy, token);
            if (_destroyed || protocol != _selectedProtocol
                || endpoint != FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked))
                return;
            var saved = CatalogMatches(endpoint)
                ? _modelCatalog.ToDictionary(model => model.ModelId, StringComparer.Ordinal)
                : new Dictionary<string, MinisModelEntry>(StringComparer.Ordinal);
            foreach (var model in catalog)
                saved[model.ModelId] = saved.TryGetValue(model.ModelId, out var oldModel)
                    ? model with { IsHidden = oldModel.IsHidden, DisplayName = oldModel.DisplayName } : model;
            if (!CatalogMatches(endpoint) && string.IsNullOrWhiteSpace(_providerLabelInput.Text))
                _providerLabel = "手动配置";
            _modelCatalog = saved.Values.ToArray();
            _catalogEndpoint = endpoint;
            _catalogProtocol = protocol;
            if (string.IsNullOrWhiteSpace(_modelIdInput.Text))
                _modelIdInput.Text = _modelCatalog.FirstOrDefault(m => !m.IsHidden)?.ModelId ?? "";
            UpdateModelChooser();
            _catalogStatus.Text = $"网关返回 {catalog.Count} 个模型（当前启用 {_modelCatalog.Count(m => !m.IsHidden)}/{_modelCatalog.Count}），点「管理模型组」可勾选或直接保存整组。";
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                _catalogStatus.Text = $"模型目录刷新失败：{ex.Message}";
        }
        finally
        {
            _applyingModel = false;
        }
    }

    private void RestoreModelSettings()
    {
        var catalog = _host.SecretStore.ReadCatalog();
        RenderProviderGroups();
        var provider = catalog.FindProvider(catalog.ActiveProviderId) ?? catalog.Providers.FirstOrDefault();
        if (provider is not null)
        {
            LoadProviderIntoEditor(provider, catalog.ActiveProviderId == provider.Id ? catalog.ActiveModelId : null);
            return;
        }
        ResetProviderEditor();
    }

    private void UpdateModelChooser()
    {
        if (_chooseModelButton is null)
            return;
        var all = MatchingCatalogModels();
        var visibleCount = all.Count(model => !model.IsHidden);
        _chooseModelButton.Enabled = visibleCount > 0;
        _chooseModelButton.Text = visibleCount == 0 ? "从目录选择默认模型" : $"从目录选择默认模型（{visibleCount} 个）";
        if (_manageModelsButton is not null)
        {
            _manageModelsButton.Enabled = all.Length > 0;
            _manageModelsButton.Text = $"管理模型组（{visibleCount}/{all.Length} 已启用）";
        }
    }

    private MinisModelEntry[] MatchingCatalogModels()
    {
        if (_catalogEndpoint is null)
            return [];
        try
        {
            if (CatalogMatches(FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked)))
                return _modelCatalog.ToArray();
        }
        catch (ArgumentException)
        {
            // The address field can be incomplete while the user is editing it.
        }
        return [];
    }

    private MinisModelEntry[] VisibleModelCatalog() =>
        MatchingCatalogModels().Where(model => !model.IsHidden).ToArray();

    private void ChooseModel()
    {
        var models = VisibleModelCatalog();
        if (models.Length == 0)
            return;

        var labels = models.Select(model =>
            string.Equals(model.DisplayName, model.ModelId, StringComparison.Ordinal)
                ? model.ModelId
                : $"{model.DisplayName}\n{model.ModelId}").ToArray();
        new AlertDialog.Builder(this)!
            .SetTitle("选择默认模型")!
            .SetItems(labels, (_, args) =>
            {
                var model = models[args.Which];
                _modelIdInput.Text = model.ModelId;
                var context = model.ContextLength is > 0 ? $"上下文 {model.ContextLength:N0}" : "上下文未知";
                var images = model.SupportsImages switch { true => "支持图片", false => "不支持图片", null => "图片能力未知" };
                _catalogStatus.Text = $"{model.DisplayName} · {context} · {images}";
            })!
            .SetNegativeButton("关闭", (_, _) => { })!
            .Show();
    }

    private async Task<bool> DisconnectTailscaleModel()
    {
        if (ModelChangeBlocked()) return false;
        if (Agent.UsesTailscale)
        {
            try { await Agent.DeactivateAsync(); }
            catch (Exception) { return false; }
            if (!_destroyed)
            {
                RenderProviderGroups();
                _settingsStatus.Text = "Tailscale 已断开。重新连接节点后可再次使用该模型组。";
            }
        }
        return true;
    }
}
