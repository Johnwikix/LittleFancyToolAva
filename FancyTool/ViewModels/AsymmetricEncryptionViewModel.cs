using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Algorithms;
using FancyToolAva.Algorithms.Encryption;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

public partial class AsymmetricEncryptionViewModel : AsymmetricCipherViewModelBase, IViewState
{
    private sealed record AlgorithmOption(string Name, IEncryptionAsymmetric Encryption,
        string[] Paddings, int[] KeyLengths, string[] KeyFormats, string[] Modes);

    private readonly AlgorithmOption[] _options =
    [
        new("RSA", new RSAEncryption(), ["Pkcs1", "OaepSHA1", "OaepSHA256", "OaepSHA384", "OaepSHA512"],
            [1024, 2048, 4096], ["PKCS#1", "PKCS#8"], []),
        new("SM2", new SM2Encryption(), [], [], [], ["C1C2C3", "C1C3C2"])
    ];

    public AsymmetricEncryptionViewModel(IViewStateService viewStateService, INotificationService notifications)
        : base(notifications) => InitializeAlgorithms(_options.Select(o => o.Name).ToArray(), viewStateService, this);

    private AlgorithmOption Current => _options[AlgorithmIndex];
    public string[] Paddings => Current.Paddings;
    public int[] KeyLengths => Current.KeyLengths;
    public string[] KeyFormats => Current.KeyFormats;
    public string[] Modes => Current.Modes;
    public bool IsPaddingVisible => Paddings.Length != 0;
    public bool IsKeyLengthVisible => KeyLengths.Length != 0;
    public bool IsKeyFormatVisible => KeyFormats.Length != 0;
    public bool IsModeVisible => Modes.Length != 0;

    public string? SelectedPadding
    {
        get;
        set
        {
            if (SetChoice(ref field, value, Paddings)) OnPropertyChanged(nameof(PaddingIndex));
        }
    }

    public int PaddingIndex => SelectedPadding == null ? 0 : Math.Max(Array.IndexOf(Paddings, SelectedPadding), 0);

    public int? SelectedKeyLength
    {
        get;
        set
        {
            if (SetChoice(ref field, value, KeyLengths)) OnPropertyChanged(nameof(KeyLengthIndex));
        }
    }

    public int KeyLengthIndex => SelectedKeyLength.HasValue ? Math.Max(Array.IndexOf(KeyLengths, SelectedKeyLength.Value), 0) : 0;

    public string? SelectedKeyFormat
    {
        get;
        set
        {
            if (SetChoice(ref field, value, KeyFormats)) OnPropertyChanged(nameof(KeyFormatIndex));
        }
    }

    public int KeyFormatIndex => SelectedKeyFormat == null ? 0 : Math.Max(Array.IndexOf(KeyFormats, SelectedKeyFormat), 0);

    public string? SelectedMode
    {
        get;
        set
        {
            if (SetChoice(ref field, value, Modes)) OnPropertyChanged(nameof(ModeIndex));
        }
    }

    public int ModeIndex => SelectedMode == null ? 0 : Math.Max(Array.IndexOf(Modes, SelectedMode), 0);

    protected override AsymmetricCipherViewState CaptureCurrent() => new()
    {
        InputText = InputText,
        OutputText = OutputText,
        PublicKey = PublicKey,
        PrivateKey = PrivateKey,
        SelectedPadding = SelectedPadding,
        SelectedKeyLength = SelectedKeyLength,
        SelectedKeyFormat = SelectedKeyFormat,
        SelectedMode = SelectedMode
    };

    protected override void RestoreCurrent(AsymmetricCipherViewState? state)
    {
        OnPropertyChanged(nameof(Paddings));
        OnPropertyChanged(nameof(KeyLengths));
        OnPropertyChanged(nameof(KeyFormats));
        OnPropertyChanged(nameof(Modes));
        OnPropertyChanged(nameof(IsPaddingVisible));
        OnPropertyChanged(nameof(IsKeyLengthVisible));
        OnPropertyChanged(nameof(IsKeyFormatVisible));
        OnPropertyChanged(nameof(IsModeVisible));

        SelectedPadding = state?.SelectedPadding is { } padding && Paddings.Contains(padding) ? padding : Paddings.FirstOrDefault();
        SelectedKeyLength = state?.SelectedKeyLength is int bits && KeyLengths.Contains(bits)
            ? bits : IsKeyLengthVisible ? 2048 : null;
        SelectedKeyFormat = state?.SelectedKeyFormat is { } format && KeyFormats.Contains(format) ? format : KeyFormats.FirstOrDefault();
        SelectedMode = state?.SelectedMode is { } mode && Modes.Contains(mode) ? mode : Modes.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedPadding));
        OnPropertyChanged(nameof(SelectedKeyLength));
        OnPropertyChanged(nameof(SelectedKeyFormat));
        OnPropertyChanged(nameof(SelectedMode));

        if (state != null) InputText = state.InputText;
        OutputText = state?.OutputText ?? string.Empty;
        PublicKey = state?.PublicKey ?? string.Empty;
        PrivateKey = state?.PrivateKey ?? string.Empty;
    }

    protected override void NotifyCommands()
    {
        GenerateKeyPairCommand.NotifyCanExecuteChanged();
        EncryptCommand.NotifyCanExecuteChanged();
        DecryptCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanUseInput))]
    private Task Encrypt() => TransformAsync(true);

    [RelayCommand(CanExecute = nameof(CanUseOutput))]
    private Task Decrypt() => TransformAsync(false);

    private Task TransformAsync(bool encrypt)
    {
        if (!(encrypt ? CanUseInput() : CanUseOutput())) return Task.CompletedTask;
        string key = encrypt ? PublicKey : PrivateKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            Notifications.ShowWarn(LocalizationRegistry.Get("Encrypt.Msg_KeyMissing"));
            return Task.CompletedTask;
        }
        var encryption = Current.Encryption;
        string input = encrypt ? InputText : OutputText;
        string mode = IsPaddingVisible ? Paddings[PaddingIndex] : Modes[ModeIndex];
        int bits = SelectedKeyLength ?? 0;
        return RunWorkerAsync(() => encrypt
            ? encryption.Encrypt(input, key, mode, bits)
            : encryption.Decrypt(input, key, mode, bits),
            result =>
            {
                if (encrypt) OutputText = result;
                else InputText = result;
            }, encrypt ? "Encrypt.Msg_EncryptFail" : "Encrypt.Msg_DecryptFail");
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task GenerateKeyPair()
    {
        if (!CanRun()) return Task.CompletedTask;
        var encryption = Current.Encryption;
        int bits = SelectedKeyLength ?? 0;
        string? format = SelectedKeyFormat;
        return RunWorkerAsync(() => format == null
            ? encryption.GenerateKeyPair()
            : encryption.GenerateKeyPair(bits, format),
            pair =>
            {
                PublicKey = pair.Item1;
                PrivateKey = pair.Item2;
            }, "Encrypt.Msg_KeyGenerationFailed");
    }

    string IViewState.ViewName => "asymmetricView";

    object IViewState.CaptureState() => new AsymmetricEncryptionViewState
    {
        AlgorithmIndex = AlgorithmIndex,
        AlgoStates = CaptureAlgorithms()
    };

    void IViewState.RestoreState(object state)
    {
        if (state is AsymmetricEncryptionViewState s) RestoreAlgorithms(s.AlgorithmIndex, s.AlgoStates);
    }
}
