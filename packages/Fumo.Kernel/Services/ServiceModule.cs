namespace Fumo.Kernel.Services;

public enum ServiceCardinality { Exclusive, Chain, Collection }
public enum ModuleState { Waiting, Active, Releasing }
public sealed record ServiceSlot(Type Contract, ServiceCardinality Cardinality = ServiceCardinality.Exclusive);
public sealed record ModuleStatus(string Id, ModuleState State, string? Error);
public sealed record ServiceTransition(string Module, string State, string? Error = null);
public sealed record ServiceModule(string Id, IReadOnlyList<ServiceSlot> Provides, IReadOnlyList<Type> Requires,
    IReadOnlyList<Type> Optional, Func<ServiceLifetime, CancellationToken, ValueTask> Activate, int Priority = 0);

/// <summary>依赖在激活边界冻结；本次发布的实现和订阅随作用域逆序撤回。</summary>
public sealed class ServiceLifetime : IAsyncDisposable
{
    private readonly Dictionary<Type, List<object>> _provided = [];
    private readonly Dictionary<Type, object[]> _inputs;
    private readonly IReadOnlyList<ServiceSlot> _slots;
    private readonly Stack<Func<ValueTask>> _cleanup = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly Lock _gate = new();
    private int _calls, _selectedCalls;
    private bool _closing;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _selectedDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ServiceLifetime(IReadOnlyList<ServiceSlot> slots, Dictionary<Type, object[]> inputs, KernelEventBus events)
    { _slots = slots; _inputs = inputs; Events = events; }
    public KernelEventBus Events { get; }
    public CancellationToken Token => _cancel.Token;
    public T? Get<T>() where T : class => All<T>().LastOrDefault();
    public IReadOnlyList<T> All<T>() where T : class => _inputs.TryGetValue(typeof(T), out var list) ? list.Cast<T>().ToArray() : [];
    public void Provide<T>(T value) where T : class => Provide(typeof(T), value);
    public void Provide(Type contract, object value)
    {
        var slot = _slots.FirstOrDefault(s => s.Contract == contract);
        if (slot is null || !contract.IsInstanceOfType(value)) throw new ArgumentException("服务与声明的契约不符：" + contract);
        if (!_provided.TryGetValue(contract, out var list))
            _provided[contract] = list = [];
        else if (slot.Cardinality != ServiceCardinality.Collection)
            throw new ArgumentException("非集合服务槽不可重复提供：" + contract);
        list.Add(value);
    }
    internal object Instance(Type contract) => _provided[contract][^1];
    internal IReadOnlyList<object> Instances(Type contract) => _provided.TryGetValue(contract, out var list) ? list : [];
    public void On<T>(Func<T, CancellationToken, ValueTask> callback) where T : notnull => OnDispose(Events.On(callback).DisposeAsync);
    public void OnDispose(Func<ValueTask> action) => _cleanup.Push(action);
    internal IDisposable Lease(bool selected = false)
    {
        lock (_gate)
        {
            if (_closing) throw new ObjectDisposedException("服务正在释放");
            _calls++;
            if (selected) _selectedCalls++;
        }
        return new CallLease(this, selected);
    }
    public IDisposable EnterCall() => Lease();
    private sealed class CallLease(ServiceLifetime owner, bool selected) : IDisposable
    {
        private ServiceLifetime? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } life) return;
            lock (life._gate)
            {
                if (--life._calls == 0 && life._closing) life._drained.TrySetResult();
                if (selected && --life._selectedCalls == 0 && life._closing) life._selectedDrained.TrySetResult();
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closing = true;
            if (_calls == 0) _drained.TrySetResult();
            if (_selectedCalls == 0) _selectedDrained.TrySetResult();
        }
        List<Exception> errors = [];
        try { await _cancel.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { errors.Add(error); }
        // Selected providers own bounded termination/output cleanup. Never dispose those resources while
        // their leased callback is still running; the registry has already stopped publishing the module.
        await _selectedDrained.Task.ConfigureAwait(false);
        var drained = true;
        // 在途调用超时不阻止撤回：清理栈照常执行，超时作为错误一并上报。
        try { await _drained.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException e) { drained = false; errors.Add(e); }
        while (_cleanup.TryPop(out var cleanup)) try { await cleanup().ConfigureAwait(false); } catch (Exception e) { errors.Add(e); }
        if (drained) _cancel.Dispose();
        if (errors.Count != 0) throw new AggregateException(errors);
    }
}
