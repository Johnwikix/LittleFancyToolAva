using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Algorithms;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public abstract partial class SymmetricCipherViewModelBase(INotificationService notifications)
    : AlgorithmToolViewModelBase<SymmetricCipherViewState>(notifications)
{
    protected abstract IEncryptionSymmetric Encryption { get; }
    public abstract string[] Paddings { get; }
    public abstract int[] KeyLengthOptions { get; }
    public bool IsKeyLengthSelectable => KeyLengthOptions.Length > 1;

    public string Key
    {
        get;
        set => SetOption(ref field, value ?? string.Empty);
    } = string.Empty;

    public string Iv
    {
        get;
        set => SetOption(ref field, value ?? string.Empty);
    } = string.Empty;

    public string? SelectedPadding
    {
        get;
        set
        {
            if (SetChoice(ref field, value, Paddings)) OnPropertyChanged(nameof(PaddingIndex));
        }
    }

    public int PaddingIndex => SelectedPadding == null ? 0 : Math.Max(Array.IndexOf(Paddings, SelectedPadding), 0);

    public int EncryptModeIndex
    {
        get;
        set => SetIndex(ref field, value, 2);
    }

    public int OutputTypeIndex
    {
        get;
        set => SetIndex(ref field, value, 2);
    }

    public int KeyIvTypeIndex
    {
        get;
        set => SetIndex(ref field, value, 3);
    }

    public int? SelectedKeyLength
    {
        get;
        set
        {
            if (!SetChoice(ref field, value, KeyLengthOptions)) return;
            OnPropertyChanged(nameof(KeyLengthIndex));
            OnPropertyChanged(nameof(KeyBitLength));
        }
    }

    public int KeyLengthIndex => SelectedKeyLength.HasValue ? Math.Max(Array.IndexOf(KeyLengthOptions, SelectedKeyLength.Value), 0) : 0;
    public int KeyBitLength => SelectedKeyLength ?? Encryption.KeyBitLength;

    private string KeyIvType => KeyIvTypeIndex switch
    {
        1 => "base64",
        2 => "hex",
        _ => "text"
    };

    protected override void NotifyCommands()
    {
        EncryptCommand.NotifyCanExecuteChanged();
        DecryptCommand.NotifyCanExecuteChanged();
        GenerateNewKeyCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanUseInput))]
    private Task Encrypt() => TransformAsync(true);

    [RelayCommand(CanExecute = nameof(CanUseOutput))]
    private Task Decrypt() => TransformAsync(false);

    private Task TransformAsync(bool encrypt)
    {
        if (!(encrypt ? CanUseInput() : CanUseOutput())) return Task.CompletedTask;
        if (Key.Length == 0)
        {
            Notifications.ShowWarn(LocalizationRegistry.Get("Encrypt.Msg_KeyMissing"));
            return Task.CompletedTask;
        }
        if (EncryptModeIndex == 1 && Iv.Length == 0)
        {
            Notifications.ShowWarn(LocalizationRegistry.Get("Encrypt.Msg_CbcNeedsIv"));
            return Task.CompletedTask;
        }

        var encryption = Encryption;
        string input = encrypt ? InputText : OutputText;
        string key = Key;
        string iv = Iv;
        string padding = Paddings[PaddingIndex];
        int bits = KeyBitLength;
        string mode = EncryptModeIndex == 0 ? "ECB" : "CBC";
        string outputType = OutputTypeIndex == 0 ? "base64" : "hex";
        string keyIvType = KeyIvType;
        return RunWorkerAsync(() => encrypt
            ? encryption.Encrypt(input, key, padding, bits, iv, mode, outputType, keyIvType)
            : encryption.Decrypt(input, key, padding, bits, iv, mode, outputType, keyIvType),
            result =>
            {
                if (encrypt) OutputText = result;
                else InputText = result;
            }, encrypt ? "Encrypt.Msg_EncryptFail" : "Encrypt.Msg_DecryptFail");
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    protected void GenerateNewKey()
    {
        if (!CanRun()) return;
        try
        {
            string key = ToolMethod.GenerateSymmetricKey(KeyBitLength, KeyIvType);
            string iv = ToolMethod.GenerateSymmetricKey(Encryption.IvBitLength, KeyIvType);
            Key = key;
            Iv = iv;
        }
        catch (Exception ex)
        {
            Notifications.ShowError(LocalizationRegistry.Get("Encrypt.Msg_KeyGenerationFailed", ex.Message));
        }
    }
}
