namespace Fumo;

// A pool lease serializes forks and retirement. A leftover journal can therefore only
// describe an interrupted operation. Never reclaim an already delivered view on open.
internal sealed record StarryViewJournal(string ViewId, string Git, string Repository, string? ImportId, string? Commit)
{
    internal string ImportRef => "refs/fumo/import/" + ImportId;
    private const string FileName = "starry-view.json";
    internal void Write(string stage) => WorkspaceFiles.Save(Path.Combine(stage, FileName), this);

    internal static async Task RecoverAsync(WorkspacePool pool, string stage)
    {
        var file = Path.Combine(stage, FileName);
        if (!File.Exists(file)) return;
        var journal = WorkspaceFiles.Read<StarryViewJournal>(file);
        if (journal.ViewId is null || !WorkspaceFiles.ShortId(journal.ViewId) || Path.IsPathFullyQualified(journal.ViewId) ||
            journal.ViewId is "." or ".." || journal.ViewId.Contains(Path.DirectorySeparatorChar) ||
            journal.ViewId.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidDataException("工作区日志的视图 ID 无效，已保留待复核。");
        var view = Path.Combine(pool.Views, journal.ViewId);
        WorkspaceFiles.Direct(view, pool.Views);
        var meta = WorkspaceService.Metadata(view);
        (string Git, string Repository, string Common, string Objects) layout;
        try
        {
            layout = StarryObjectImport.ValidateTrustedGit(journal.Git, journal.Repository, pool.Views, requireExisting: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidDataException("工作区日志的 Git 路径或对象目录无效，已保留待复核。", error);
        }
        string git = layout.Git, repository = layout.Repository;
        string? commit = null;
        if (journal.Commit != null)
        {
            try { commit = WorkspaceGit.Oid(journal.Commit).ToLowerInvariant(); }
            catch (ArgumentException) { throw new InvalidDataException("工作区日志的提交 ID 无效，已保留待复核。"); }
        }
        if (File.Exists(meta))
        {
            var r = WorkspaceFiles.Read<WorkspaceRecord>(meta);
            if (!WorkspaceService.IsBuiltinProviderName(r.Provider) || r.RequiresSessionExecution || r.ExecutionBinding != null ||
                r.ExecutionProviderId != null || r.ExecutionIntentProviderId != null || r.HistoryStoreKey != null ||
                !WorkspaceFiles.Comparer.Equals(r.Identity.ViewRoot, view) || !WorkspaceFiles.Comparer.Equals(r.SourceGit, git) ||
                !WorkspaceFiles.Comparer.Equals(r.Repository, repository) ||
                !string.Equals(r.Identity.BaseCommit, commit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("工作区日志与视图身份不一致，已保留待复核。");
            if (!r.Ready || r.Retired)
            {
                pool.Retire(view, pool.Views);
                File.Delete(WorkspaceService.OwnerFile(view));
                File.Delete(meta);
            }
        }
        if (commit != null && !File.Exists(meta))
            await WorkspaceCache.UnpinIfUnused(pool, git, repository, commit);
        if (journal.ImportId != null)
        {
            if (!Guid.TryParseExact(journal.ImportId, "N", out var importGuid) || importGuid == Guid.Empty)
                throw new InvalidDataException("Invalid pending import");
            if (Directory.Exists(layout.Objects))
                StarryObjectImport.CleanupOwnedImportArtifacts(layout.Common, layout.Objects, journal.ImportId, default);
            if (commit != null && Directory.Exists(git))
                await StarryObjectImport.ReleaseImportRefAsync(git, repository, layout.Common, journal.ImportRef, commit, default);
        }
    }
}
