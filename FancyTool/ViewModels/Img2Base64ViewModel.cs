using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Helpers;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public partial class Img2Base64ViewModel(
    IImageConversionService images,
    IFileDialogService dialogs,
    INotificationService notifications) : TextToolViewModelBase(notifications), IDisposable
{
    private string? _decodedSource;
    private (long Length, DateTime Modified) _sourceVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayPath))]
    public partial string ImagePath { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview), nameof(DisplayPath))]
    public partial Bitmap? ImagePreview { get; private set; }

    public bool HasPreview => ImagePreview != null;
    public string DisplayPath => HasPreview && ImagePath.Length == 0
        ? LocalizationRegistry.Get("Img2Base64.Title_Decoded") : ImagePath;

    public string Base64Input
    {
        get => InputText;
        set => InputText = value;
    }

    protected override void OnInputChanged()
    {
        OnPropertyChanged(nameof(Base64Input));
        DecodeCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Base64Preview), nameof(Base64Length), nameof(HasOutput))]
    public partial string Base64Output { get; private set; } = string.Empty;

    public bool HasOutput => Base64Output.Length > 0;
    public string Base64Preview => Base64Output.Length <= 165 ? Base64Output
        : Base64Output[..80] + "\n...\n" + Base64Output[^80..];

    public string Base64Length => HasOutput
        ? LocalizationRegistry.Get("Img2Base64.Label_CharCount", Base64Output.Length) : string.Empty;

    protected override void NotifyCommands()
    {
        UploadImageCommand.NotifyCanExecuteChanged();
        EncodeCommand.NotifyCanExecuteChanged();
        DecodeCommand.NotifyCanExecuteChanged();
        DecodeFromClipboardCommand.NotifyCanExecuteChanged();
        DecodeFromFileCommand.NotifyCanExecuteChanged();
        CopyBase64Command.NotifyCanExecuteChanged();
        SaveDecodedImageCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private bool CanStart() => CanRun();
    private bool CanEncode() => CanRun() && ImagePath.Length != 0;
    private bool CanDecode() => CanRun() && !string.IsNullOrWhiteSpace(Base64Input);
    private bool CanCopy() => CanRun() && HasOutput;
    private bool CanSave() => CanRun() && HasPreview;
    private bool CanCancel() => IsBusy && CanCancelOperation;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        CancelOperation();
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task UploadImage()
    {
        if (!CanStart()) return;
        string title = LocalizationRegistry.Get("Img2Base64.Picker_SelectImage");
        var filter = new FilePickerFileType(title)
        {
            Patterns = BatchInputFormats.Image.Select(x => "*" + x).Order().ToArray()
        };
        string? path = await dialogs.PickOpenFileAsync(title, [filter]);
        if (path != null) await LoadImageFromPathAsync(path);
    }

    public Task LoadImageFromPathAsync(string path)
    {
        if (!CanStart()) return Task.CompletedTask;
        ClearPreview();
        return RunOperationAsync(async ct =>
        {
            var version = await Task.Run(() => ReadVersion(path), ct);
            byte[]? bytes = await images.LoadPreviewPngAsync(path, ct);
            return (version, bytes);
        }, loaded =>
        {
            var preview = CreatePreview(loaded.bytes);
            _sourceVersion = loaded.version;
            ImagePath = path;
            ImagePreview = preview;
            Base64Input = string.Empty;
        }, "Img2Base64.Msg_ReadFailed");
    }

    private static (long, DateTime) ReadVersion(string path)
    {
        var file = new FileInfo(path);
        if (file.Length > ImageConversionService.MaxBase64Bytes)
            throw new InvalidDataException(LocalizationRegistry.Get("Img2Base64.Msg_InputTooLarge"));
        return (file.Length, file.LastWriteTimeUtc);
    }

    private async Task VerifySourceAsync(CancellationToken ct)
    {
        string path = ImagePath;
        if (await Task.Run(() => ReadVersion(path), ct) != _sourceVersion)
            throw new IOException(LocalizationRegistry.Get("Img2Base64.Msg_SourceChanged"));
    }

    [RelayCommand(CanExecute = nameof(CanEncode))]
    private Task Encode()
    {
        if (!CanEncode()) return Task.CompletedTask;
        Base64Output = string.Empty;
        string path = ImagePath;
        return RunOperationAsync(async ct =>
        {
            await VerifySourceAsync(ct);
            string? text = await images.ImageToBase64Async(path, ct);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(text))
                throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_DecodeFailed"));
            bool copied = await ClipboardHelper.TrySetTextAsync(text);
            return (text, copied);
        }, result =>
        {
            Base64Output = result.text;
            ReportCopy(result.copied, LocalizationRegistry.Get("Img2Base64.Msg_CharCountCopied", result.text.Length));
        }, "Img2Base64.Msg_EncodeFailed");
    }

    [RelayCommand(CanExecute = nameof(CanDecode))]
    private Task Decode() => CanDecode()
        ? DecodeAsync(_ => Task.FromResult<string?>(Base64Input), "Img2Base64.Msg_DecodeFailInput")
        : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task DecodeFromClipboard() => DecodeAsync(ClipboardHelper.ReadTextAsync, "Img2Base64.Msg_DecodeFailClipboard");

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task DecodeFromFile()
    {
        if (!CanStart()) return;
        string title = LocalizationRegistry.Get("Img2Base64.Picker_SelectBase64File");
        string? path = await dialogs.PickOpenFileAsync(title,
            [new(title) { Patterns = ["*.txt", "*.b64", "*.base64", "*.b64txt"] }]);
        if (path == null) return;
        await DecodeAsync(ct => Task.Run<string?>(async () =>
        {
            using var input = File.OpenRead(path);
            if (input.Length > ImageConversionService.MaxBase64Chars)
                throw new InvalidDataException(LocalizationRegistry.Get("Img2Base64.Msg_InputTooLarge"));
            using var reader = new StreamReader(input);
            return await reader.ReadToEndAsync(ct);
        }, ct), "Img2Base64.Msg_DecodeFileError");
    }

    private Task DecodeAsync(Func<CancellationToken, Task<string?>> read, string errorKey)
    {
        if (!CanStart()) return Task.CompletedTask;
        ClearPreview();
        return RunOperationAsync(async ct =>
        {
            string? text = await read(ct);
            ct.ThrowIfCancellationRequested();
            byte[]? bytes = string.IsNullOrWhiteSpace(text) ? null : await images.Base64ToPreviewPngAsync(text, ct);
            return (text, bytes);
        }, result =>
        {
            if (string.IsNullOrWhiteSpace(result.text))
            {
                Notifications.ShowWarn(LocalizationRegistry.Get("Img2Base64.Msg_ClipboardNoText"));
                return;
            }
            // 长文本的编辑器只排版首尾。保存取已解码的同一份原文，后续编辑不会改变预览的来源。
            ImagePreview = CreatePreview(result.bytes);
            _decodedSource = result.text;
            Base64Input = result.text;
            Notifications.ShowSuccess(LocalizationRegistry.Get("Img2Base64.Msg_Decoded"));
        }, errorKey);
    }

    private static Bitmap CreatePreview(byte[]? bytes) => ImagePreviewHelper.ToBitmap(bytes)
        ?? throw new InvalidDataException(LocalizationRegistry.Get("ImageConvert.Msg_DecodeFailed"));

    [RelayCommand(CanExecute = nameof(CanCopy))]
    private Task CopyBase64() => !CanCopy() ? Task.CompletedTask :
        RunOperationAsync(_ => ClipboardHelper.TrySetTextAsync(Base64Output),
            copied => ReportCopy(copied, LocalizationRegistry.Get("Img2Base64.Msg_Copied")), "Img2Base64.Msg_ClipboardFail");

    private void ReportCopy(bool copied, string success)
    {
        if (copied) Notifications.ShowSuccess(success);
        else Notifications.ShowError(LocalizationRegistry.Get("Img2Base64.Msg_ClipboardFail"));
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveDecodedImage()
    {
        if (!CanSave()) return;
        string? path = await dialogs.PickSaveFileAsync(LocalizationRegistry.Get("Img2Base64.Picker_SaveImage"),
            "decoded.png", [new(LocalizationRegistry.Get("Img2Base64.Picker_Png")) { Patterns = ["*.png"] }]);
        if (path == null || !CanSave()) return;
        // 保存对话框只确认过原路径，自动补后缀不能顺带覆盖另一张图片。
        bool overwrite = Path.HasExtension(path);
        if (!overwrite) path += ".png";
        if (!Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
        {
            Notifications.ShowWarn(LocalizationRegistry.Get("Img2Base64.Msg_PngOnly"));
            return;
        }
        await RunOperationAsync(async ct =>
        {
            if (_decodedSource is { } text)
            {
                byte[] png = await images.Base64ToPngAsync(text, ct);
                using var output = new AtomicOutputFile(path);
                await File.WriteAllBytesAsync(output.TemporaryPath, png, ct);
                output.Commit(ct, overwrite);
            }
            else
            {
                await VerifySourceAsync(ct);
                await images.ConvertImageFormatAsync(ImagePath, path, "png", ct, overwrite: overwrite);
            }
            return path;
        }, saved => Notifications.ShowSuccess(LocalizationRegistry.Get("Img2Base64.Msg_ImageSaved", saved)),
            "Img2Base64.Msg_SaveFail");
    }

    private void ClearPreview()
    {
        _decodedSource = null;
        ImagePath = string.Empty;
        Base64Output = string.Empty;
        var prior = ImagePreview;
        ImagePreview = null;
        prior?.Dispose();
    }

    public void Dispose()
    {
        _ = StopAsync();
        ClearPreview();
        Base64Input = string.Empty;
    }
}
