using FancyToolAva.Algorithms;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using Microsoft.Extensions.DependencyInjection;

namespace FancyToolAva.ViewModels;

public partial class SymmetricEncryptionViewModel : SymmetricCipherViewModelBase, IViewState
{
    private sealed record AlgorithmOption(string Name, IEncryptionSymmetric Encryption, string[] Paddings, int[] KeyLengths);

    private readonly AlgorithmOption[] _options;
    private AlgorithmOption Current => _options[AlgorithmIndex];
    protected override IEncryptionSymmetric Encryption => Current.Encryption;
    public override int[] KeyLengthOptions => Current.KeyLengths;
    public override string[] Paddings => Current.Paddings;

    public SymmetricEncryptionViewModel(
        [FromKeyedServices("AES")] IEncryptionSymmetric aes,
        [FromKeyedServices("DES")] IEncryptionSymmetric des,
        [FromKeyedServices("SM4")] IEncryptionSymmetric sm4,
        INotificationService notificationService,
        IViewStateService viewStateService)
        : base(notificationService)
    {
        _options =
        [
            new("AES", aes, ["PKCS7", "Zeros", "None"], [128, 192, 256]),
            new("DES", des, ["PKCS7", "Zeros", "None"], [64]),
            new("SM4", sm4, ["PKCS7", "ISO10126", "ZEROBYTE"], [128])
        ];
        InitializeAlgorithms(_options.Select(o => o.Name).ToArray(), viewStateService, this);
    }

    protected override SymmetricCipherViewState CaptureCurrent() => new()
    {
        InputText = InputText,
        OutputText = OutputText,
        Key = Key,
        Iv = Iv,
        SelectedPadding = SelectedPadding,
        EncryptModeIndex = EncryptModeIndex,
        OutputTypeIndex = OutputTypeIndex,
        KeyIvTypeIndex = KeyIvTypeIndex,
        SelectedKeyLength = SelectedKeyLength
    };

    protected override void RestoreCurrent(SymmetricCipherViewState? state)
    {
        OnPropertyChanged(nameof(Paddings));
        OnPropertyChanged(nameof(KeyLengthOptions));
        OnPropertyChanged(nameof(IsKeyLengthSelectable));
        SelectedKeyLength = state?.SelectedKeyLength is int bits && KeyLengthOptions.Contains(bits)
            ? bits : KeyLengthOptions[0];
        SelectedPadding = state?.SelectedPadding is { } padding && Paddings.Contains(padding) ? padding : Paddings[0];
        OnPropertyChanged(nameof(SelectedKeyLength));
        OnPropertyChanged(nameof(SelectedPadding));

        if (state != null)
        {
            EncryptModeIndex = state.EncryptModeIndex is 0 or 1 ? state.EncryptModeIndex : 0;
            OutputTypeIndex = state.OutputTypeIndex is 0 or 1 ? state.OutputTypeIndex : 0;
            KeyIvTypeIndex = state.KeyIvTypeIndex is >= 0 and <= 2 ? state.KeyIvTypeIndex : 0;
            InputText = state.InputText;
        }
        OutputText = state?.OutputText ?? string.Empty;
        Key = state?.Key ?? string.Empty;
        Iv = state?.Iv ?? string.Empty;
        // 只初始化空白配置。改生成长度、切换算法和恢复手填值都不能覆盖已有密钥。
        if (state == null || Key.Length == 0 && Iv.Length == 0 && InputText.Length == 0 && OutputText.Length == 0)
            GenerateNewKey();
    }

    string IViewState.ViewName => "symmetricView";

    object IViewState.CaptureState() => new SymmetricEncryptionViewState
    {
        AlgorithmIndex = AlgorithmIndex,
        AlgoStates = CaptureAlgorithms()
    };

    void IViewState.RestoreState(object state)
    {
        if (state is SymmetricEncryptionViewState s) RestoreAlgorithms(s.AlgorithmIndex, s.AlgoStates);
    }
}
