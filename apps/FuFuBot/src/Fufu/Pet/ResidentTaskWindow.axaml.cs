using System.Collections.ObjectModel;
using Avalonia.Controls;
using FuFuCode.Fufu.Bot;
using FuFuCode.Fufu.Assistant;
using Avalonia.Threading;

namespace FuFuCode.Fufu.Pet;

public sealed record ResidentTaskRow(string State, string Title, string SourceText, string Detail, string Updated);

/// <summary>Real local turn receipts and separately labelled external observations; never starts or replays work.</summary>
public sealed partial class ResidentTaskWindow : Window
{
    private readonly ResidentTaskStore _tasks;
    private readonly ObservableCollection<ResidentTaskRow> _rows = new();
    private readonly AssistantRunStore? _runs;
    private bool _closed;

    public ResidentTaskWindow(ResidentTaskStore tasks, AssistantRunStore? runs = null)
    {
        _tasks = tasks;
        _runs = runs;
        InitializeComponent();
        TaskList.ItemsSource = _rows;
        RefreshButton.Click += (_, _) => Refresh();
        CloseButton.Click += (_, _) => Close();
        if (_runs is not null) _runs.Changed += OnRunsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            if (_runs is not null) _runs.Changed -= OnRunsChanged;
        };
        Refresh();
    }

    private void OnRunsChanged() => Dispatcher.UIThread.Post(() => { if (!_closed) Refresh(); });

    private void Refresh()
    {
        _rows.Clear();
        StorageWarning.Text = _runs?.StorageDiagnostic;
        StorageWarning.IsVisible = !string.IsNullOrWhiteSpace(StorageWarning.Text);
        foreach (var run in (_runs?.Runs ?? []).OrderByDescending(r => r.UpdatedAt))
        {
            _rows.Add(new(run.State switch
            {
                AssistantRunState.Queued => "排队",
                AssistantRunState.Running => "执行中",
                AssistantRunState.AwaitingApproval => "待审批",
                AssistantRunState.Completed => "回合结束",
                AssistantRunState.Failed => "失败",
                AssistantRunState.Cancelled => "已取消",
                _ => "结果未知",
            }, run.Request, $"本地自办 · {run.Source} · {run.Id}", run.Result ?? "由 FUFU 本地会话执行。",
                run.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm")));
        }
        foreach (var task in _tasks.Tasks.OrderByDescending(x => x.UpdatedAt))
        {
            var detail = task.State switch
            {
                ResidentTaskState.Succeeded => task.Result ?? "任务已完成",
                ResidentTaskState.Failed => task.Error ?? "任务失败",
                ResidentTaskState.Awaiting => task.Error ?? "等待审批",
                _ => task.Prompt,
            };
            _rows.Add(new(
                task.State switch
                {
                    ResidentTaskState.Queued => "排队",
                    ResidentTaskState.Running => "运行中",
                    ResidentTaskState.Awaiting => "待审批",
                    ResidentTaskState.Succeeded => "已完成",
                    ResidentTaskState.Failed => "失败",
                    ResidentTaskState.Cancelled => "已取消",
                    _ => task.State.ToString(),
                },
                task.Title,
                $"观察记录（非本地执行） · {task.Source} · {task.SessionId ?? task.Subject}",
                detail,
                task.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm")));
        }
    }
}
