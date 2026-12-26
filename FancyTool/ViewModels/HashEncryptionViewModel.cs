using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

public partial class HashEncryptionViewModel : HashViewModelBase, IViewState
{
    private sealed record AlgorithmOption(string Name, IEncryptionAbstract Encryption, string[] Modes, int[] OutputLengths);

    private readonly AlgorithmOption[] _options =
    [
        new("MD5", new Md5Encryption(), [], [32, 16]),
        new("SHA", new SHAEncrpytion(), ["SHA1", "SHA256", "SHA384", "SHA512"], []),
        new("SM3", new SM3Encryption(), [], [])
    ];

    public HashEncryptionViewModel(IViewStateService viewStateService, INotificationService notifications)
        : base(notifications) => InitializeAlgorithms(_options.Select(o => o.Name).ToArray(), viewStateService, this);

    private AlgorithmOption Current => _options[AlgorithmIndex];
    public string[] Modes => Current.Modes;
    public int[] OutputLengths => Current.OutputLengths;
    public bool IsModeVisible => Modes.Length > 0;
    public bool IsOutputLengthVisible => OutputLengths.Length > 0;

    public string? SelectedMode
    {
        get;
        set
        {
            if (!SetChoice(ref field, value, Modes)) return;
            OutputText = string.Empty;
            OnPropertyChanged(nameof(ModeIndex));
        }
    }

    public int ModeIndex => SelectedMode == null ? 0 : Math.Max(Array.IndexOf(Modes, SelectedMode), 0);

    public int? SelectedOutputLength
    {
        get;
        set
        {
            if (!SetChoice(ref field, value, OutputLengths)) return;
            OutputText = string.Empty;
            OnPropertyChanged(nameof(OutputLengthIndex));
        }
    }

    public int OutputLengthIndex => SelectedOutputLength.HasValue ? Math.Max(Array.IndexOf(OutputLengths, SelectedOutputLength.Value), 0) : 0;

    protected override HashViewState CaptureCurrent() => new()
    {
        InputText = InputText,
        OutputText = OutputText,
        CaseIndex = CaseIndex,
        SelectedMode = SelectedMode,
        SelectedOutputLength = SelectedOutputLength
    };

    protected override void RestoreCurrent(HashViewState? state)
    {
        OnPropertyChanged(nameof(Modes));
        OnPropertyChanged(nameof(OutputLengths));
        OnPropertyChanged(nameof(IsModeVisible));
        OnPropertyChanged(nameof(IsOutputLengthVisible));

        CaseIndex = state != null && (uint)state.CaseIndex < (uint)Cases.Length ? state.CaseIndex : 0;
        SelectedMode = state?.SelectedMode is { } mode && Modes.Contains(mode) ? mode : Modes.FirstOrDefault();
        SelectedOutputLength = state?.SelectedOutputLength is int length && OutputLengths.Contains(length)
            ? length : IsOutputLengthVisible ? OutputLengths[0] : null;
        OnPropertyChanged(nameof(SelectedMode));
        OnPropertyChanged(nameof(SelectedOutputLength));

        if (state != null) InputText = state.InputText;
        // 只读摘要应与恢复后的选项匹配。损坏的存档不能把大段任意文本送进结果框。
        int expectedLength = SelectedOutputLength ?? SelectedMode switch
        {
            "SHA1" => 40,
            "SHA384" => 96,
            "SHA512" => 128,
            _ => 64
        };
        OutputText = state != null && InputText.Length != 0 && state.CaseIndex == CaseIndex &&
            state.SelectedMode == SelectedMode && state.SelectedOutputLength == SelectedOutputLength &&
            state.OutputText?.Length == expectedLength && state.OutputText.All(Uri.IsHexDigit)
            ? state.OutputText : string.Empty;
    }

    protected override void NotifyCommands() => EncryptCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanUseInput))]
    private Task Encrypt()
    {
        if (!CanUseInput()) return Task.CompletedTask;
        var encryption = Current.Encryption;
        string input = InputText;
        string letterCase = Cases[CaseIndex];
        int length = SelectedOutputLength ?? 0;
        string? mode = SelectedMode;
        return RunWorkerAsync(() => encryption.Encrypt(input, letterCase, length, mode),
            result => OutputText = result, "Hash.Msg_Failed");
    }

    string IViewState.ViewName => "hashView";

    object IViewState.CaptureState() => new HashEncryptionViewState
    {
        AlgorithmIndex = AlgorithmIndex,
        AlgoStates = CaptureAlgorithms()
    };

    void IViewState.RestoreState(object state)
    {
        if (state is HashEncryptionViewState s) RestoreAlgorithms(s.AlgorithmIndex, s.AlgoStates);
    }
}
