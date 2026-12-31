using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.Core;

namespace FuFuCode.App.ViewModels;

/// <summary>只持有当前对话的页头信息；搜索按需读取宿主索引，不再维护另一棵会话树。</summary>
public sealed partial class ConversationHeaderViewModel : ViewModelBase
{
    private readonly Func<string, Task>? _rename;

    public ConversationHeaderViewModel(string? id = null, string? name = null, string? projectPath = null,
        Func<string, Task>? rename = null, IReadOnlyList<SessionDirectoryBinding>? additionalDirectories = null)
    {
        Id = id;
        _currentName = name ?? string.Empty;
        ProjectPath = projectPath ?? string.Empty;
        ProjectName = string.IsNullOrWhiteSpace(projectPath) ? string.Empty : Path.GetFileName(Path.TrimEndingDirectorySeparator(projectPath));
        _additionalDirectories = additionalDirectories?.ToArray() ?? [];
        _rename = rename;
    }

    public string? Id { get; }
    public string ProjectPath { get; private set; }
    public string ProjectName { get; private set; }
    public bool HasProject => ProjectName.Length != 0;
    public bool CanRename => _rename is not null;
    public string Title => string.IsNullOrWhiteSpace(CurrentName) ? FuFuCode.Core.SessionTitles.NewSession : CurrentName;

    public void UpdateProject(string projectPath)
    {
        var nextPath = projectPath ?? string.Empty;
        var nextName = string.IsNullOrWhiteSpace(nextPath)
            ? string.Empty
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(nextPath));
        if (string.Equals(ProjectPath, nextPath, StringComparison.Ordinal) &&
            string.Equals(ProjectName, nextName, StringComparison.Ordinal))
            return;
        ProjectPath = nextPath;
        ProjectName = nextName;
        OnPropertyChanged(nameof(ProjectPath));
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(ProjectDisplayName));
        OnPropertyChanged(nameof(ProjectSummary));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProjectDisplayName)), NotifyPropertyChangedFor(nameof(ProjectSummary))]
    private IReadOnlyList<SessionDirectoryBinding> _additionalDirectories;

    public string ProjectDisplayName =>
        AdditionalDirectories.Count > 0 && HasProject
            ? $"{ProjectName} (+{AdditionalDirectories.Count})"
            : ProjectName;

    public string ProjectSummary
    {
        get
        {
            if (!HasProject) return "无项目";
            if (AdditionalDirectories.Count == 0) return ProjectName;
            var lines = new List<string>(AdditionalDirectories.Count + 1)
            {
                $"主目录：{ProjectName} ({ProjectPath})"
            };
            foreach (var dir in AdditionalDirectories)
                lines.Add($"+ [{dir.DisplayName}] ({dir.AccessCode}) {dir.Path}");
            return string.Join("\n", lines);
        }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title))]
    private string _currentName;
    [ObservableProperty] private string _renameDraft = string.Empty;
    [ObservableProperty] private bool _isRenaming;

    [RelayCommand]
    private void BeginRename()
    {
        if (!CanRename) return;
        RenameDraft = CurrentName;
        IsRenaming = true;
    }

    [RelayCommand] private void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private async Task SaveNameAsync()
    {
        if (_rename is null || string.IsNullOrWhiteSpace(RenameDraft)) return;
        IsRenaming = false;
        await _rename(RenameDraft.Trim());
    }
}
