using Avalonia.Controls;
using Avalonia.Interactivity;
using FuFuCode.App.Integration;
using FuFuCode.App.Views;
using FuFuCode.Core;
using Microsoft.Data.Sqlite;
using AppProgram = FuFuCode.App.Program;

namespace FuFuCode.App.Tests;

internal static class StartupMetadataTests
{
    public static void Run(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("startup-metadata-").FullName;
        var oldRoot = AppProgram.SelfTestDataRoot;
        var oldMode = AppProgram.SelfTestMode;
        AppProgram.SelfTestDataRoot = root;
        AppProgram.SelfTestMode = true;
        try
        {
            var layout = new AppDataLayout(root);
            var store = new DesktopMetadataStore(layout);
            const int future = DesktopMetadataStore.SchemaVersion + 1;
            store.SetPreference("test.sentinel", "keep");
            SetVersion(store.DatabasePath, future);
            using var first = new StartupWindow(root);
            first.CheckBlocked(checks, future);
            CheckVersion(checks, store.DatabasePath, future);
            SetVersion(store.DatabasePath, DesktopMetadataStore.SchemaVersion);
            first.Click(first.Shell.StartupRetryButton);
            checks.Check(TestUiHost.Pump(() => first.Shell.StartupPickProject.IsVisible),
                "retry reopens the picker without starting a session in the process working directory");
            checks.Equal("keep", new DesktopMetadataStore(layout).GetPreference("test.sentinel"), "preferences survive retry");
            first.Close();

            ProjectPreferences.RecordOpened(store, root);
            SetVersion(store.DatabasePath, future);
            var missingId = Guid.NewGuid().ToString("N");
            using var resume = new StartupWindow(root, missingId);
            resume.CheckBlocked(checks, future);
            SetVersion(store.DatabasePath, DesktopMetadataStore.SchemaVersion);
            resume.Click(resume.Shell.StartupRetryButton);
            checks.Check(TestUiHost.Pump(() => resume.Shell.StartupOpenOtherButton.IsVisible) &&
                resume.Shell.StartupText.Text?.Contains(missingId, StringComparison.Ordinal) == true &&
                resume.Window.OptionsForTesting.ProjectPath is null && resume.OpenAttempts == 0,
                "retry preserves the requested missing session even with an available recent project");
            SetVersion(store.DatabasePath, future);
            resume.Click(resume.Shell.StartupOpenOtherButton);
            resume.CheckBlocked(checks, future);
            SetVersion(store.DatabasePath, DesktopMetadataStore.SchemaVersion);
            resume.Click(resume.Shell.StartupRetryButton);
            checks.Check(TestUiHost.Pump(() => resume.Shell.StartupPickProject.IsVisible) &&
                resume.Shell.StartupRecentProjects.Items.Cast<string>().Contains(root) && resume.OpenAttempts == 0,
                "retry after opening another project lists recent projects without auto-opening one");
        }
        finally
        {
            AppProgram.SelfTestDataRoot = oldRoot;
            AppProgram.SelfTestMode = oldMode;
            Directory.Delete(root, recursive: true);
        }
    }

    private static void SetVersion(string path, int version)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA user_version = {version}";
        command.ExecuteNonQuery();
    }

    private static void CheckVersion(Checks checks, string path, int expected)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        checks.Equal(expected, Convert.ToInt32(command.ExecuteScalar()), "future metadata is never downgraded");
    }

    private sealed class StartupWindow : IDisposable
    {
        internal MainWindow Window { get; }
        internal IMainWindowShell Shell => Window;
        internal int OpenAttempts { get; private set; }

        internal StartupWindow(string root, string? session = null)
        {
            Window = new MainWindow(new AppOptions(AppSessionMode.Real, null, session, AppDataRootOverride: root));
            Window.OpenHostForTesting = _ =>
            {
                OpenAttempts++;
                throw new InvalidOperationException("Unexpected host connection during startup resolution");
            };
            Window.Show();
        }

        internal void CheckBlocked(Checks checks, int version)
        {
            checks.Check(TestUiHost.Pump(() => Shell.StartupRetryButton.IsVisible) && Window.IsVisible &&
                Shell.StartupOverlay.IsVisible && !Shell.StartupOpenOtherButton.IsVisible &&
                Shell.StartupText.Text?.Contains($"第 {version} 版", StringComparison.Ordinal) == true &&
                OpenAttempts == 0, "unsupported metadata keeps the real window open with update guidance and retry");
        }

        internal void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        internal void Close()
        {
            if (!Window.IsVisible) return;
            Window.Close();
            TestUiHost.Pump(() => !Window.IsVisible);
        }
        public void Dispose() => Close();
    }
}
