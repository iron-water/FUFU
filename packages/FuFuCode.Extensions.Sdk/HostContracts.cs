using System.Text.Json;
using Fumo.Kernel;

namespace FuFuCode.Core
{
    public sealed record ChangedFile(string Path, string? OldPath, string Kind, string? IndexStatus,
        string? WorktreeStatus, bool Exists, bool? IsBinary, IReadOnlyList<string> ToolCallIds,
        int? AddedLines = null, int? RemovedLines = null)
    {
        public bool? IsNew => Kind is "added" or "untracked" ? true : Kind is "written" or "missing" ? null : false;
        public bool? IsDeleted => Kind == "deleted" ? true : Exists ? false : null;
    }

    public sealed record ChangeRangeReport(string Scope, string Root, bool Available,
        IReadOnlyList<ChangedFile> Files, string? Error, int ExcludedToolPaths = 0);
}

namespace FuFuCode.Core.Hosting
{
    /// <summary>Display state of the provider attached to this live session. TargetId is a stable
    /// provider-defined identity, never a display name. The observation stamp is single-use and bound
    /// to this subscription. Neither the stamp nor the revision grants permission. A null observation
    /// revision means no verified setting change can be submitted.</summary>
    public sealed record HostWorkspaceProviderState(string SessionId, string SessionEpoch, string ProviderId,
        string ExtensionId, string TargetId, string Scope, string SubscriptionStamp, string? ObservationRevision,
        IReadOnlyList<PolicyEntry> Settings)
    {
        /// <summary>Provider support at this observation, not permission to edit; the Guard still
        /// checks the full candidate, current locks and target. Empty means read-only.</summary>
        public IReadOnlyList<string> WritableKeys { get; init; } = [];
    }

    public sealed record HostDiagramRendererInfo(string ExtensionId, IReadOnlyList<string> Fences, IReadOnlyList<string> FileSuffixes);

    public sealed record HostDiagramRenderArgs(
        string Format,
        string? SourceText = null,
        string? SourceBase64 = null,
        string? FilePath = null,
        bool IsDark = false,
        int MaxWidthPx = 1280,
        int MaxHeightPx = 960);

    public sealed record HostDiagramRenderResult(
        bool Supported,
        bool Ok,
        string? ExtensionId,
        string MediaType,
        string? DataBase64,
        string? Error);
}
