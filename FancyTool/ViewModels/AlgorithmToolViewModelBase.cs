using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

/// <summary>仅缓存未选中的算法。切回时取出快照，清空当前文本后不再额外持有它。</summary>
public abstract class AlgorithmToolViewModelBase<TState>(INotificationService notifications)
    : TextToolViewModelBase(notifications) where TState : class
{
    private readonly Dictionary<string, TState> _inactive = [];
    private bool _initialized;
    private bool _switchingAlgorithm;
    public string[] Algorithms { get; private set; } = [];

    private int _algorithmIndex;
    public int AlgorithmIndex
    {
        get => _algorithmIndex;
        set
        {
            if (_switchingAlgorithm || value == _algorithmIndex || (uint)value >= (uint)Algorithms.Length) return;
            _inactive[Algorithms[_algorithmIndex]] = CaptureCurrent();
            Activate(value);
        }
    }

    protected void InitializeAlgorithms(string[] names, IViewStateService states, IViewState view)
    {
        Algorithms = names;
        // Register 可同步恢复存档，避免为即将被覆盖的默认配置生成密钥。
        states.Register(view);
        if (!_initialized) Activate(0);
    }

    private void Activate(int index)
    {
        _switchingAlgorithm = true;
        try
        {
            SetOption(ref _algorithmIndex, index, name: nameof(AlgorithmIndex));
            _inactive.Remove(Algorithms[index], out var state);
            RestoreCurrent(state);
            _initialized = true;
        }
        finally
        {
            _switchingAlgorithm = false;
        }
    }

    protected abstract TState CaptureCurrent();
    protected abstract void RestoreCurrent(TState? state);

    protected Dictionary<string, TState> CaptureAlgorithms() =>
        new(_inactive) { [Algorithms[AlgorithmIndex]] = CaptureCurrent() };

    protected void RestoreAlgorithms(int index, Dictionary<string, TState>? states)
    {
        _inactive.Clear();
        if (states != null)
        {
            foreach (string name in Algorithms)
                if (states.TryGetValue(name, out var state) && state != null) _inactive.Add(name, state);
        }
        InputText = string.Empty;
        Activate((uint)index < (uint)Algorithms.Length ? index : 0);
    }
}
