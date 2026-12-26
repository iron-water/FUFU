// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo.Kernel;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Extensions.Chrix.App;

/// <summary>Editor for a proposal to the host, not a Machine API settings form.</summary>
internal sealed class WorkspaceResourceEditor
{
    private readonly (string Key, TextBox Input)[] fields =
    [
        (ChrixPermissions.Cpus, new() { Name = "ChrixHostCpus", PlaceholderText = "vCPU", Width = 82, MaxLength = 5 }),
        (ChrixPermissions.RamMiB, new() { Name = "ChrixHostRamMiB", PlaceholderText = "RAM (MiB)", Width = 110, MaxLength = 5 }),
    ];
    private readonly Button apply = new() { Name = "ChrixApplyHostSettings", Content = "向宿主提交一项" };
    private HostWorkspaceProviderState? state;
    private bool active;

    internal WorkspaceResourceEditor(Action<HostWorkspaceProviderState, IReadOnlyDictionary<string, JsonElement>> submit)
    {
        var panel = new StackPanel { Spacing = 4 };
        foreach (var (key, input) in fields)
        {
            var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new TextBlock { Text = key == ChrixPermissions.Cpus ? "vCPU" : "RAM MiB", Width = 60,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            row.Children.Add(input);
            panel.Children.Add(row);
            input.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) Update(); };
        }
        panel.Children.Add(apply);
        apply.Click += (_, _) =>
        {
            if (state is { } expected && TryProposal() is { } patch) submit(expected, patch);
        };
        View = panel;
        Update();
    }

    internal Control View { get; }

    internal void SetObservation(HostWorkspaceProviderState? observed)
    {
        state = observed;
        foreach (var (key, field) in fields)
            field.Text = Resource(key)?.Current.ToString(CultureInfo.InvariantCulture) ?? "";
        Update();
    }

    internal void SetActive(bool value)
    {
        active = value;
        Update();
    }

    private void Update()
    {
        foreach (var (key, input) in fields)
            input.IsEnabled = active && Editable(key) != null;
        apply.IsEnabled = TryProposal() != null;
    }

    private (PolicyEntry Entry, int Current)? Resource(string key)
    {
        if (state is not { Scope: ChrixApi.StoppedSettingsScope }) return null;
        var entries = state.Settings.Where(entry => entry.Key == key).Take(2).ToArray();
        if (entries.Length != 1 || entries[0].ValueStatus != "observed") return null;
        var actual = entries[0].Value switch
        {
            int n => n,
            JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt32(out int n) => n,
            _ => 0,
        };
        return ChrixPermissions.ValidResource(key, actual) ? (entries[0], actual) : null;
    }

    private (PolicyEntry Entry, int Current)? Editable(string key) =>
        state is { } observed && ChrixApi.IsMachineRevision(observed.ObservationRevision) &&
        observed.WritableKeys.Contains(key, StringComparer.Ordinal) && Resource(key) is { } actual &&
        actual.Entry.ModelExposed && !actual.Entry.Locked ? actual : null;

    private IReadOnlyDictionary<string, JsonElement>? TryProposal()
    {
        if (!active || state == null) return null;
        var requested = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, field) in fields)
        {
            if (Editable(key) is not { } view) continue;
            if (!int.TryParse(field.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int next) ||
                !ChrixPermissions.ValidResource(key, next)) return null;
            if (next == view.Current) continue;
            var value = ChrixApi.Element(next);
            if (view.Entry.Bound is { } raw)
            {
                // A UI check for immediate feedback, never the authority. The host rechecks
                // precisely these normalized values against its current layered decision.
                try { if (!PermissionLockBound.Allows(PermissionLockBound.Validate(raw), value)) return null; }
                catch (ArgumentException) { return null; }
            }
            requested.Add(key, value);
        }
        return requested.Count == 1 ? new ReadOnlyDictionary<string, JsonElement>(requested) : null;
    }
}
