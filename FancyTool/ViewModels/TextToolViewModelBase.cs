using FancyToolAva.Services;
using System.Runtime.CompilerServices;

namespace FancyToolAva.ViewModels;

/// <summary>页面只在 UI 线程拍快照和发布结果。任务运行中发生编辑、恢复状态或退出时，旧结果作废。</summary>
public abstract class TextToolViewModelBase : ViewModelBase, IShutdownParticipant
{
    private readonly UiOperationTracker _operations = new();
    private CancellationTokenSource? _operation;
    private long _version;

    protected TextToolViewModelBase(INotificationService notifications)
    {
        Notifications = notifications;
        Input = new(this);
        Output = new(this);
    }

    protected internal INotificationService Notifications { get; }

    public TextToolEditorViewModel Input { get; }
    public TextToolEditorViewModel Output { get; }

    // 编辑器、计算和状态存档共用同一个原文，预览不作为输入。
    public string InputText
    {
        get => Input.Text;
        set => Input.Text = value;
    }

    public string OutputText
    {
        get => Output.Text;
        set => Output.Text = value;
    }

    public bool IsBusy
    {
        get;
        private set
        {
            if (SetProperty(ref field, value)) NotifyAvailability();
        }
    }

    protected bool Stopping => _operations.Stopping;
    protected bool CanCancelOperation => _operation is { IsCancellationRequested: false };
    protected void CancelOperation() => UiOperationTracker.Cancel(_operation);

    internal bool CanEdit => !IsBusy && !_operations.Stopping;
    protected internal bool CanRun() => _operation == null && CanEdit;
    protected bool CanUseInput() => CanRun() && InputText.Length != 0;
    protected bool CanUseOutput() => CanRun() && OutputText.Length != 0;

    protected abstract void NotifyCommands();
    protected virtual void OnInputChanged() { }

    internal void TextChanged(TextToolEditorViewModel editor, bool availabilityChanged)
    {
        _version++;
        if (editor == Input) OnInputChanged();
        OnPropertyChanged(editor == Input ? nameof(InputText) : nameof(OutputText));
        if (availabilityChanged) NotifyCommands();
    }

    private void NotifyAvailability()
    {
        NotifyCommands();
        Input.NotifyCommands();
        Output.NotifyCommands();
    }

    // ComboBox 的 ItemsSource 更新时会短暂提交 -1/null。真实选项不应随之丢失。
    protected bool SetOption<T>(ref T field, T value, bool valid = true, [CallerMemberName] string? name = null)
    {
        if (!valid || !SetProperty(ref field, value, name)) return false;
        _version++;
        return true;
    }

    protected bool SetIndex(ref int field, int value, int count, [CallerMemberName] string? name = null) =>
        SetOption(ref field, value, (uint)value < (uint)count, name);

    protected bool SetChoice(ref string? field, string? value, string[] options, [CallerMemberName] string? name = null) =>
        SetOption(ref field, value, options.Length == 0 ? value == null : value != null && options.Contains(value), name);

    protected bool SetChoice(ref int? field, int? value, int[] options, [CallerMemberName] string? name = null) =>
        SetOption(ref field, value, options.Length == 0 ? value == null : value.HasValue && options.Contains(value.Value), name);

    protected Task RunWorkerAsync<T>(Func<T> work, Action<T> publish, string failureKey, bool warn = false) =>
        RunOperationAsync(ct => Task.Run(work, ct), publish, failureKey, warn);

    internal async Task RunOperationAsync<T>(Func<CancellationToken, Task<T>> work, Action<T> publish,
        string failureKey, bool warn = false, bool keepEditorEnabled = false)
    {
        if (!CanRun()) return;
        using var lease = _operations.Begin();
        using var source = new CancellationTokenSource();
        _operation = source;
        long version = _version;
        try
        {
            // 短文本粘贴沿用 TextBox 的选择区与撤销栈，读取剪贴板时不要抢走键盘焦点。
            if (keepEditorEnabled) NotifyAvailability();
            else IsBusy = true;
            // 库调用进入执行后通常无法中断，必须等它真正完成再释放依赖。
            T result = await work(source.Token);
            if (!source.IsCancellationRequested && version == _version) publish(result);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (source.IsCancellationRequested || version != _version) return;
            if (warn) Notifications.ShowWarn(LocalizationRegistry.Get(failureKey));
            else Notifications.ShowError(LocalizationRegistry.Get(failureKey, ex.Message));
        }
        finally
        {
            _operation = null;
            if (keepEditorEnabled) NotifyAvailability();
            else IsBusy = false;
        }
    }

    public Task StopAsync()
    {
        bool stopping = _operations.Stopping;
        Task drained = _operations.Stop();
        if (!stopping)
        {
            UiOperationTracker.Cancel(_operation);
            NotifyAvailability();
        }
        return drained;
    }
}
