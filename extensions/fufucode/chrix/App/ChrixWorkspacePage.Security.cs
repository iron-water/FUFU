// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using Chrix.Sdk;
using Chrix.Ui;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Chrix.App;

internal sealed record ChrixSecurityResult(bool Success, string Message);

internal sealed record ChrixBudgetSnapshot(string Budget, string Metrics);

internal sealed partial class ChrixWorkspacePage
{
    /// <summary>Lock projection rows for the P7 security keys (capture and budget) of the exact
    /// bound instance, from the current verified host observation only.</summary>
    internal IReadOnlyList<ChrixLockState> SecurityLockRows(ChrixMachineIdentity bound) =>
        HostLocks(bound).Where(x => x.Key.StartsWith("chrix.events.", StringComparison.Ordinal) ||
            x.Key.StartsWith("chrix.budget.", StringComparison.Ordinal)).ToArray();

    /// <summary>Whether the P7 security center may dispatch a guarded operation right now:
    /// the same verified session authority the shared view uses, never a persisted fallback.</summary>
    internal bool SecurityOperable
    {
        get
        {
            if (disposed || isolated || stopping.IsCancellationRequested || !ready || !inventoryReady || !attached || occluded ||
                reading || submitting || session is not { } bridge || watcher is not { } source || source.IsCancellationRequested ||
                pin is not { } route || route.Machine is not { } owner || observation is not { } observed ||
                visibleOwner is not { } bound || observationVersion != Volatile.Read(ref sessionVersion) ||
                owner != bound || observed.TargetId != bound.InstanceId || !WorkspaceSessionLocks.Matches(bridge, route, observed))
                return false;
            return true;
        }
    }

    /// <summary>Route-pinned connector for the background event subscription. It reuses the
    /// same guarded route connection as the shared view; a connection made after the route
    /// stopped being verified is disposed and cancelled instead of being used.</summary>
    internal Func<CancellationToken, Task<MachineClient>> FeedConnector(ManagementRoute route, CancellationTokenSource source) =>
        async cancellation =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, source.Token);
            var client = await Task.Run(() => routes.ConnectAsync(route, linked.Token), linked.Token).ConfigureAwait(false);
            if (Current(source) && ready && inventoryReady && !linked.IsCancellationRequested) return client;
            await client.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException();
        };

    /// <summary>Validate the capture request locally before any host interaction. The full
    /// three-key candidate is always explicit so lock evaluation never guesses omitted values.</summary>
    internal static bool TryParseCaptureRequest(bool enabled, string? prefixesText, string? retentionText,
        out string[] prefixes, out int retention, out string error)
    {
        prefixes = [];
        retention = 0;
        error = "";
        if (!ChrixEventWire.TryParsePrefixes(prefixesText, out prefixes))
        {
            error = "无效的写入前缀：最多 8 个规范客体绝对路径（如 /work/out），每项不超过 256 UTF-8 字节，且不得重复。";
            return false;
        }
        if (!int.TryParse((retentionText ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out retention) ||
            retention is < 1 or > 86400)
        {
            error = "无效的保留时长：需要 1–86400 秒的整数。";
            return false;
        }
        return true;
    }

    /// <summary>Validate a machine budget request. Blank metrics mean "no limit" and are
    /// evaluated as `null` against the lock registry; every value must fit the registered
    /// 1..9007199254740991 integer domain. At least one limit is required by the wire shape.</summary>
    internal static bool TryParseBudgetRequest(IReadOnlyDictionary<string, string?> text, string? action,
        out Dictionary<string, JsonElement> candidate, out Dictionary<string, string> limits, out string error)
    {
        candidate = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        limits = new Dictionary<string, string>(StringComparer.Ordinal);
        error = "";
        if (action is not ("pause" or "terminate"))
        {
            error = "无效的越界动作：需要 pause 或 terminate。";
            return false;
        }
        bool any = false;
        foreach (string metric in ChrixEventWire.BudgetMetrics)
        {
            string raw = (text.TryGetValue(metric, out var value) ? value : null)?.Trim() ?? "";
            string key = ChrixEventWire.BudgetKey(metric);
            if (raw.Length == 0)
            {
                candidate[key] = ChrixApi.Element<long?>(null);
                continue;
            }
            if (!ChrixEventWire.TryCanonicalU64(raw, out ulong limit) || limit == 0 || limit > 9007199254740991)
            {
                error = $"无效的预算上限 {metric}：需要 1–9007199254740991 的十进制整数（留空表示不限制）。";
                return false;
            }
            any = true;
            candidate[key] = ChrixApi.Element((long)limit);
            limits[metric] = limit.ToString(CultureInfo.InvariantCulture);
        }
        if (!any)
        {
            error = "至少需要一项预算上限；清除预算请使用“清除预算”。";
            return false;
        }
        candidate[ChrixEventWire.BudgetActionKey] = ChrixApi.Element(action);
        return true;
    }

    internal async Task<ChrixSecurityResult> ConfigureCaptureAsync(bool enabled, string? prefixesText, string? retentionText,
        CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!TryParseCaptureRequest(enabled, prefixesText, retentionText, out var prefixes, out int retention, out string invalid))
            return new(false, invalid);
        try
        {
            var (route, source, observed, bound) = RequireSharedAuthority();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            await using var probe = await ProbeBoundAsync(route, source, bound, token).ConfigureAwait(true);
            var client = probe.Client;
            if (!client.Supports("events") || !client.Supports("kernelEvents"))
                return new(false, "daemon 未宣告 events / kernelEvents 能力，无法配置内核事件捕获。");
            if (!AgreesWithObservation(observed, probe.Machine, out string mismatch)) return new(false, mismatch);
            var candidate = new List<(string Key, JsonElement Value)>
            {
                (ChrixEventWire.EnabledKey, ChrixApi.Element(enabled)),
                (ChrixEventWire.PrefixesKey, ChrixApi.Element(prefixes)),
                (ChrixEventWire.RetentionKey, ChrixApi.Element(retention)),
            };
            var checks = candidate
                .Select(item => SharedMutationRules.Demand(observed.Settings, routes, route, item.Key, item.Value, "machine"))
                .ToArray();
            var guard = GuardShared(new(route, source, observed, observationVersion, Volatile.Read(ref sessionVersion), bound, checks));
            var parameters = new Dictionary<string, object?>
            {
                ["name"] = bound.Name,
                ["expectedId"] = bound.InstanceId,
                ["enabled"] = enabled,
                ["writePrefixes"] = prefixes,
                ["retentionSeconds"] = retention,
            };
            token.ThrowIfCancellationRequested();
            guard();
            JsonElement response;
            try
            {
                response = await client.CallAsync("events.configure", parameters, token).ConfigureAwait(true);
            }
            catch (ChrixRpcException e) when (e.Code == -32003)
            {
                return new(false, "daemon 不支持该捕获配置（例如运行中不可热配置）；未更改。");
            }
            catch (ChrixRpcException e) when (e.Code == -32005)
            {
                RequestHostRevalidate();
                return new(false, "机器实例已变化（expectedId 冲突）；未更改捕获配置。");
            }
            catch (ChrixRpcException e) when (e.Code == -32004)
            {
                RequestHostRevalidate();
                return new(false, "机器不存在；未更改捕获配置。");
            }
            catch (ChrixRpcException e) when (e.Code == -32602)
            {
                return new(false, "daemon 拒绝了捕获配置参数；未更改。");
            }
            if (!ChrixEventWire.TryParseCaptureResult(response, bound.Name, out bool echoEnabled, out var echoPrefixes, out int echoRetention) ||
                echoEnabled != enabled || echoRetention != retention || !echoPrefixes.SequenceEqual(prefixes, StringComparer.Ordinal))
            {
                RequestHostRevalidate();
                return new(false, "daemon 未确认请求的捕获配置；请重新核验实际状态，不会重放。");
            }
            return new(true, echoEnabled
                ? $"捕获已启用 · {echoPrefixes.Length} 个前缀 · 保留 {echoRetention} s"
                : $"捕获已停用 · 保留 {echoRetention} s");
        }
        catch (UnauthorizedAccessException e) { return new(false, "宿主策略拒绝：" + e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(false, "操作已取消。"); }
        catch (Exception e) when (SecurityRecoverable(e))
        {
            RequestHostRevalidate();
            return new(false, "结果未核实；正在核验实际状态，不会重试。");
        }
    }

    internal async Task<ChrixSecurityResult> SetBudgetAsync(IReadOnlyDictionary<string, string?> text, string? action, CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!TryParseBudgetRequest(text, action, out var candidate, out var limits, out string invalid))
            return new(false, invalid);
        try
        {
            var (route, source, observed, bound) = RequireSharedAuthority();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            await using var probe = await ProbeBoundAsync(route, source, bound, token).ConfigureAwait(true);
            var client = probe.Client;
            if (!client.Supports("events") || !client.Supports("resourceBudgets"))
                return new(false, "daemon 未宣告 events / resourceBudgets 能力，无法修改预算。");
            if (!AgreesWithObservation(observed, probe.Machine, out string mismatch)) return new(false, mismatch);
            var checks = candidate
                .Select(item => SharedMutationRules.Demand(observed.Settings, routes, route, item.Key, item.Value, "machine"))
                .ToArray();
            var guard = GuardShared(new(route, source, observed, observationVersion, Volatile.Read(ref sessionVersion), bound, checks));
            var parameters = new Dictionary<string, object?>
            {
                ["name"] = bound.Name,
                ["expectedId"] = bound.InstanceId,
                ["limits"] = limits,
                ["action"] = action,
            };
            token.ThrowIfCancellationRequested();
            guard();
            JsonElement response;
            try
            {
                response = await client.CallAsync("budget.set", parameters, token).ConfigureAwait(true);
            }
            catch (ChrixRpcException e) when (e.Code == -32003)
            {
                return new(false, "daemon 无法按这些上限执行预算（能力或计量不可用）；未设置。");
            }
            catch (ChrixRpcException e) when (e.Code == -32004)
            {
                RequestHostRevalidate();
                return new(false, "机器不存在；未设置预算。");
            }
            catch (ChrixRpcException e) when (e.Code == -32005)
            {
                RequestHostRevalidate();
                return new(false, "机器实例已变化（expectedId 冲突）；未设置预算。");
            }
            catch (ChrixRpcException e) when (e.Code == -32602)
            {
                return new(false, "daemon 拒绝了预算参数；未设置。");
            }
            if (!ChrixEventWire.TryReadBudget(response, bound.Name, out string revision, out var echoLimits, out string echoAction) ||
                echoAction != action || echoLimits.Count != limits.Count ||
                limits.Any(pair => !echoLimits.TryGetValue(pair.Key, out var echoed) || echoed != pair.Value))
            {
                RequestHostRevalidate();
                return new(false, "daemon 未确认请求的预算；请重新核验实际状态，不会重放。");
            }
            string summary = string.Join(" · ", ChrixEventWire.BudgetMetrics.Where(limits.ContainsKey).Select(m => $"{m}={limits[m]}"));
            return new(true, $"预算已设置 · r{revision} · {action} · {summary}");
        }
        catch (UnauthorizedAccessException e) { return new(false, "宿主策略拒绝：" + e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(false, "操作已取消。"); }
        catch (Exception e) when (SecurityRecoverable(e))
        {
            RequestHostRevalidate();
            return new(false, "结果未核实；正在核验实际状态，不会重试。");
        }
    }

    internal async Task<ChrixSecurityResult> ClearBudgetAsync(CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        try
        {
            var (route, source, observed, bound) = RequireSharedAuthority();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            await using var probe = await ProbeBoundAsync(route, source, bound, token).ConfigureAwait(true);
            var client = probe.Client;
            if (!client.Supports("events") || !client.Supports("resourceBudgets"))
                return new(false, "daemon 未宣告 events / resourceBudgets 能力，无法清除预算。");
            if (!AgreesWithObservation(observed, probe.Machine, out string mismatch)) return new(false, mismatch);
            var checks = new List<SharedLockCheck>();
            foreach (string metric in ChrixEventWire.BudgetMetrics)
                checks.Add(SharedMutationRules.Demand(observed.Settings, routes, route, ChrixEventWire.BudgetKey(metric),
                    ChrixApi.Element<long?>(null), "machine"));
            checks.Add(SharedMutationRules.DemandUnconstrained(observed.Settings, routes, route, ChrixEventWire.BudgetActionKey, "machine"));
            var guard = GuardShared(new(route, source, observed, observationVersion, Volatile.Read(ref sessionVersion), bound, checks.ToArray()));
            var parameters = new Dictionary<string, object?> { ["name"] = bound.Name, ["expectedId"] = bound.InstanceId };
            token.ThrowIfCancellationRequested();
            guard();
            JsonElement response;
            try
            {
                response = await client.CallAsync("budget.clear", parameters, token).ConfigureAwait(true);
            }
            catch (ChrixRpcException e) when (e.Code is -32003 or -32004)
            {
                return new(false, e.Code == -32004 ? "机器没有可清除的预算。" : "daemon 不支持清除预算。");
            }
            catch (ChrixRpcException e) when (e.Code == -32005)
            {
                RequestHostRevalidate();
                return new(false, "机器实例已变化（expectedId 冲突）；未清除预算。");
            }
            catch (ChrixRpcException e) when (e.Code == -32602)
            {
                return new(false, "daemon 拒绝了清除预算参数。");
            }
            if (!ChrixEventWire.TryReadRemoved(response))
            {
                RequestHostRevalidate();
                return new(false, "daemon 未确认清除预算；请重新核验实际状态，不会重放。");
            }
            return new(true, "预算已清除 · 被暂停的工作负载不会隐式恢复。");
        }
        catch (UnauthorizedAccessException e) { return new(false, "宿主策略拒绝：" + e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(false, "操作已取消。"); }
        catch (Exception e) when (SecurityRecoverable(e))
        {
            RequestHostRevalidate();
            return new(false, "结果未核实；正在核验实际状态，不会重试。");
        }
    }

    internal async Task<ChrixSecurityResult> ResumeBudgetAsync(CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        try
        {
            var (route, source, observed, bound) = RequireSharedAuthority();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            await using var probe = await ProbeBoundAsync(route, source, bound, token).ConfigureAwait(true);
            var client = probe.Client;
            if (!client.Supports("events") || !client.Supports("resourceBudgets"))
                return new(false, "daemon 未宣告 events / resourceBudgets 能力，无法恢复工作负载。");
            if (!AgreesWithObservation(observed, probe.Machine, out string mismatch)) return new(false, mismatch);
            var guard = GuardShared(new(route, source, observed, observationVersion, Volatile.Read(ref sessionVersion), bound, []));
            var parameters = new Dictionary<string, object?> { ["name"] = bound.Name, ["expectedId"] = bound.InstanceId };
            token.ThrowIfCancellationRequested();
            guard();
            JsonElement response;
            try
            {
                response = await client.CallAsync("budget.resume", parameters, token).ConfigureAwait(true);
            }
            catch (ChrixRpcException e) when (e.Code == -32003)
            {
                return new(false, "daemon 未准入恢复（当前预算或计量不支持暂停后恢复）。");
            }
            catch (ChrixRpcException e) when (e.Code == -32004)
            {
                return new(false, "机器没有生效中的预算或没有可恢复的工作负载。");
            }
            catch (ChrixRpcException e) when (e.Code == -32005)
            {
                RequestHostRevalidate();
                return new(false, "机器实例已变化（expectedId 冲突）；未恢复。");
            }
            catch (ChrixRpcException e) when (e.Code == -32602)
            {
                return new(false, "daemon 拒绝了恢复参数。");
            }
            if (!ChrixEventWire.TryReadResumed(response))
            {
                RequestHostRevalidate();
                return new(false, "daemon 未确认恢复；请重新核验实际状态，不会重放。");
            }
            return new(true, "已恢复运行（当前预算准入通过）。");
        }
        catch (UnauthorizedAccessException e) { return new(false, "宿主策略拒绝：" + e.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(false, "操作已取消。"); }
        catch (Exception e) when (SecurityRecoverable(e))
        {
            RequestHostRevalidate();
            return new(false, "结果未核实；正在核验实际状态，不会重试。");
        }
    }

    /// <summary>Read the effective machine budget and current metrics sample over one fresh
    /// route-pinned connection. Reads dispatch no mutation and evaluate no candidate.</summary>
    internal async Task<(bool Success, string Message, ChrixBudgetSnapshot? Snapshot)> ReadBudgetStateAsync(CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        try
        {
            var (route, source, observed, bound) = RequireSharedAuthority();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            await using var probe = await ProbeBoundAsync(route, source, bound, token).ConfigureAwait(true);
            var client = probe.Client;
            if (!client.Supports("events") || !client.Supports("resourceBudgets"))
                return (false, "daemon 未宣告 events / resourceBudgets 能力；预算与计量不可用。", null);
            var parameters = new Dictionary<string, object?> { ["name"] = bound.Name, ["expectedId"] = bound.InstanceId };
            string budget;
            try
            {
                var reply = await client.CallAsync("budget.get", parameters, token).ConfigureAwait(true);
                budget = ChrixEventWire.FormatBudget(reply, bound.Name) ?? "预算读数无法核验";
            }
            catch (ChrixRpcException e) when (e.Code is -32004 or -32003)
            {
                budget = "未设置机器预算";
            }
            string metrics;
            try
            {
                var reply = await client.CallAsync("metrics.get", parameters, token).ConfigureAwait(true);
                metrics = ChrixEventWire.FormatMetrics(reply) ?? "计量读数无法核验";
            }
            catch (ChrixRpcException e) when (e.Code is -32004 or -32003)
            {
                metrics = "计量不可用（daemon 未返回样本）";
            }
            return (true, "", new ChrixBudgetSnapshot(budget, metrics));
        }
        catch (UnauthorizedAccessException e) { return (false, "宿主策略拒绝：" + e.Message, null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (false, "操作已取消。", null); }
        catch (Exception e) when (SecurityRecoverable(e)) { return (false, "无法读取预算状态；请稍后重试。", null); }
    }

    private bool AgreesWithObservation(HostWorkspaceProviderState observed, MachineState machine, out string failure)
    {
        failure = "";
        if (ChrixApi.IsMachineRevision(observed.ObservationRevision) &&
            (machine.Revision is null || machine.Revision != observed.ObservationRevision))
        {
            RequestHostRevalidate();
            failure = "宿主观察早于当前机器配置；正在重新核验，未派发。";
            return false;
        }
        try { DemandObservedValues(observed, machine); }
        catch (UnauthorizedAccessException e)
        {
            RequestHostRevalidate();
            failure = "宿主观察与当前机器不一致：" + e.Message;
            return false;
        }
        if ((observed.Scope == ChrixApi.StoppedSettingsScope) != (machine.State == "stopped"))
        {
            RequestHostRevalidate();
            failure = "宿主观察 scope 与当前机器状态不一致；正在重新核验，未派发。";
            return false;
        }
        return true;
    }

    private static bool SecurityRecoverable(Exception e) => RouteFailure(e) || e is OperationCanceledException ||
        e is ChrixRpcException or ChrixProtocolException or JsonException;
}
