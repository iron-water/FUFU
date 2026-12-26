// SPDX-License-Identifier: GPL-2.0-or-later
using FuFuCode.Extensions.Sdk;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Subscription-fed machine topology summary. It is derived only from the event
/// stream of the currently verified bound page; a topology view (Labmem or a sidebar panel)
/// reads this snapshot through the existing declarative extension panel point.</summary>
internal sealed record ChrixTopologySnapshot(
    string State,
    string Machine,
    IReadOnlyList<string> Nodes,
    int Accepted,
    int Gaps,
    int Duplicates)
{
    internal static ChrixTopologySnapshot Empty { get; } = new("未绑定已核验的 Chrix 会话", "", [], 0, 0, 0);
}

internal sealed class ChrixTopologyHub
{
    private readonly object gate = new();
    private ChrixTopologySnapshot snapshot = ChrixTopologySnapshot.Empty;
    private Action? retry;

    internal event Action? Changed;

    internal ChrixTopologySnapshot Read()
    {
        lock (gate) return snapshot;
    }

    internal void Publish(ChrixTopologySnapshot next, Action? onRetry = null)
    {
        lock (gate)
        {
            snapshot = next;
            if (onRetry is not null) retry = onRetry;
            else if (next.Machine.Length == 0) retry = null;
        }
        Changed?.Invoke();
    }

    internal void RequestRetry()
    {
        Action? action;
        lock (gate) action = retry;
        action?.Invoke();
    }

    /// <summary>Declarative sidebar panel (existing extension point), mountable by App and
    /// FUI, that renders the live topology subscription snapshot.</summary>
    internal ExtensionPanel CreatePanel() => new("chrix-topology", "Chrix 活动拓扑", BuildSnapshot,
        new SidebarPanelOptions(ShowInSidebar: true, Icon: "◫", AppIconKey: "AppsList", ShortTitle: "Chrix 拓扑",
            DefaultZone: SidebarZone.Right, Order: 95));

    internal ExtensionPanelSnapshot BuildSnapshot()
    {
        var snap = Read();
        var lines = new List<SidebarPanelLine>();
        if (snap.Nodes.Count == 0) lines.Add(new(snap.State, SidebarPanelTone.Quiet));
        else
            foreach (string node in snap.Nodes)
                lines.Add(new(node, node.StartsWith("  ", StringComparison.Ordinal) ? SidebarPanelTone.Plain : SidebarPanelTone.Info));
        return new("Chrix 活动拓扑",
            [
                new("状态", snap.State),
                new("机器", snap.Machine.Length == 0 ? "—" : snap.Machine),
                new("接受", snap.Accepted.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("重复", snap.Duplicates.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("缺口", snap.Gaps.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ],
            snap.Nodes,
            [
                new("retry", "重新订阅事件流", _ =>
                {
                    RequestRetry();
                    return ValueTask.FromResult("已请求重新订阅事件流。");
                }),
            ],
            Lines: lines);
    }
}
