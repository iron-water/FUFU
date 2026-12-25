namespace FuFuCode.Core.Backend;

/// <summary>Optional workspace UI write capability of an already selected permission handler.
/// Report only observed keys that this exact scope and daemon revision allow the handler to
/// apply atomically. This is not a grant; the host still checks the entire proposed candidate
/// and supplies a one-shot Guard. Register under IExtensionPermissionHandler, not a new slot.</summary>
public interface IWorkspaceSettingsPermissionHandler : IExtensionPermissionHandler
{
    IReadOnlyList<string> GetAtomicallyWritableSettings(ExtensionPermissionTarget target,
        ExtensionPermissionSnapshot observation);
}
