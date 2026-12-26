using System.Text.Json;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Models;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public partial class FileEncryptionViewModel : BatchFileViewModel<EncryptionFileItem>, IViewState
{
    private readonly IFileEncryptionService _fileEncryptionService;
    string IViewState.ViewName => "fileEncryptionView";

    private readonly IDialogService _confirmations;
    private bool _keyBackedUp;
    private bool _lastEncrypt;
    public override string DropHint => LocalizationRegistry.Get("FileEnc.Hint_Drop");
    protected override Task ResumePendingAsync() => ProcessAsync(_lastEncrypt, unfinishedOnly: true);
    protected override string FilePickerTitle => LocalizationRegistry.Get("FileEnc.Picker_SelectFiles");
    protected override string FolderPickerTitle => LocalizationRegistry.Get("FileEnc.Picker_SelectFolder");
    protected override IReadOnlyList<FilePickerFileType> FileTypes => [FilePickerFileTypes.All];
    protected override EncryptionFileItem CreateItem(string path) => new(path);

    public string? OutputDirectory
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
                OpenOutputFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public string Key
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                _keyBackedUp = false;
                ExportKeyIvCommand.NotifyCanExecuteChanged();
            }
        }
    } = string.Empty;

    public string Iv
    {
        get => field;
        set
        {
            if (SetProperty(ref field, value))
            {
                _keyBackedUp = false;
                ExportKeyIvCommand.NotifyCanExecuteChanged();
            }
        }
    } = string.Empty;

    public int KeyLengthIndex
    {
        get => field;
        set
        {
            if (value is >= 0 and <= 2)
                SetProperty(ref field, value);
        }
    }

    public int KeyIvTypeIndex
    {
        get => field;
        set
        {
            if (value is >= 0 and <= 2 && SetProperty(ref field, value))
                _keyBackedUp = false;
        }
    } = 2;

    public FileEncryptionViewModel(IFileEncryptionService fileEncryptionService,
        IFileDialogService fileDialogService, INotificationService notificationService, IViewStateService viewStateService,
        IDialogService confirmations)
        : base(fileDialogService, notificationService, viewStateService)
    {
        _fileEncryptionService = fileEncryptionService;
        _confirmations = confirmations;
        viewStateService.Register(this);
        // 只在首次打开或用户明确要求时生成。修改长度、格式不能覆盖导入的内容。
        GenerateKey();
    }

    protected override void RefreshCommands()
    {
        SelectOutputDirectoryCommand.NotifyCanExecuteChanged();
        OpenOutputFolderCommand.NotifyCanExecuteChanged();
        StartEncryptCommand.NotifyCanExecuteChanged();
        StartDecryptCommand.NotifyCanExecuteChanged();
        ExportKeyIvCommand.NotifyCanExecuteChanged();
        ImportKeyIvCommand.NotifyCanExecuteChanged();
        GenerateKeyCommand.NotifyCanExecuteChanged();
    }

    object IViewState.CaptureState() => new FileEncryptionViewState
    {
        KeyLengthIndex = KeyLengthIndex,
        KeyIvTypeIndex = KeyIvTypeIndex,
        OutputDirectory = OutputDirectory
    };

    void IViewState.RestoreState(object state)
    {
        if (state is FileEncryptionViewState s)
        {
            KeyLengthIndex = Math.Clamp(s.KeyLengthIndex, 0, 2);
            OutputDirectory = s.OutputDirectory;
            KeyIvTypeIndex = Math.Clamp(s.KeyIvTypeIndex, 0, 2);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task SelectOutputDirectory()
    {
        string? folder = await Dialogs.PickFolderAsync(LocalizationRegistry.Get("FileEnc.Picker_SelectOutputDir"));
        if (folder != null)
        {
            OutputDirectory = folder;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenOutputFolder))]
    private void OpenOutputFolder()
    {
        if (!string.IsNullOrEmpty(OutputDirectory))
            Dialogs.OpenInExplorer(OutputDirectory);
    }

    private bool CanOpenOutputFolder()
        => CanModify() && !string.IsNullOrWhiteSpace(OutputDirectory);

    [RelayCommand(CanExecute = nameof(CanModify))]
    private void GenerateKey()
    {
        if (!CanModify()) return;
        int bitLen = 128 + 64 * KeyLengthIndex;
        string keyIvType = GetSelectedKeyIvType();
        Key = ToolMethod.GenerateSymmetricKey(bitLen, keyIvType);
        Iv = ToolMethod.GenerateSymmetricKey(128, keyIvType);
    }

    [RelayCommand(CanExecute = nameof(CanExportKeyIv))]
    private async Task ExportKeyIv()
    {
        if (!CanExportKeyIv()) return;
        using var work = Operations.Begin();
        IsBusy = true;
        try
        {
            await SaveKeyAsync(new KeyIvDto(Key, Iv, GetSelectedKeyIvType()), true, CancellationToken.None);
        }
        finally { IsBusy = false; }
    }

    private bool UsesCurrentKey(KeyIvDto dto) =>
        Key == dto.Key && Iv == dto.Iv && GetSelectedKeyIvType() == dto.Format;

    private async Task<bool> ConfirmBackupAsync(KeyIvDto dto, CancellationToken ct)
    {
        if (!UsesCurrentKey(dto) || ct.IsCancellationRequested) return false;
        if (_keyBackedUp) return true;
        var choice = await _confirmations.ConfirmFileKeyBackupAsync();
        if (ct.IsCancellationRequested || !UsesCurrentKey(dto)) return false;
        if (choice == FileKeyBackupChoice.Export)
            return await SaveKeyAsync(dto, false, ct);
        if (choice != FileKeyBackupChoice.AlreadySaved) return false;
        _keyBackedUp = true;
        return true;
    }

    private async Task<bool> SaveKeyAsync(KeyIvDto dto, bool showSuccess, CancellationToken ct)
    {
        try
        {
            FileEncryptionService.ValidateKeyAndIv(dto.Key, dto.Iv, dto.Format);
            IReadOnlyList<FilePickerFileType> filters =
            [
                new(LocalizationRegistry.Get("FileEnc.Msg_KeyFile")) { Patterns = ["*.json"] }
            ];
            string? path = await Dialogs.PickSaveFileAsync(LocalizationRegistry.Get("FileEnc.Picker_ExportKey"),
                $"key-iv-{DateTime.Now:yyyyMMdd-HHmmss}.json", filters);
            if (path == null || ct.IsCancellationRequested || Operations.Stopping || IsDisposed || !UsesCurrentKey(dto))
                return false;

            // 已有目标可能是当前待加密的源文件、已完成的输出，或指向它们的链接。
            bool exists = await Task.Run(() => File.Exists(path), ct);
            var protectedPaths = exists ? FileItems.Select(row => (row.FilePath, row.OutputPath)).ToArray() : [];
            await Task.Run(() =>
            {
                foreach (var (input, outputPath) in protectedPaths)
                {
                    ct.ThrowIfCancellationRequested();
                    AtomicOutputFile.EnsureDifferentPaths(input, path);
                    if (outputPath != null) AtomicOutputFile.EnsureDifferentPaths(outputPath, path);
                }
                using var output = new AtomicOutputFile(path, privateFile: true);
                using (var stream = File.Open(output.TemporaryPath, FileMode.Truncate, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(stream, dto, ViewStatesJsonContext.Default.KeyIvDto);
                output.Commit(ct, overwrite: exists);
            }, ct);
            if (ct.IsCancellationRequested || Operations.Stopping || IsDisposed || !UsesCurrentKey(dto)) return false;
            _keyBackedUp = true;
            if (showSuccess)
                Notifications.ShowSuccess(LocalizationRegistry.Get("FileEnc.Msg_ExportSuccess", path));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (!Operations.Stopping && !IsDisposed && !ct.IsCancellationRequested)
                Notifications.ShowError(LocalizationRegistry.Get("FileEnc.Msg_ExportFail", ex.Message));
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task ImportKeyIv()
    {
        if (!CanModify()) return;
        IReadOnlyList<FilePickerFileType> filters =
        [
            new(LocalizationRegistry.Get("FileEnc.Msg_KeyFile")) { Patterns = ["*.json"] },
            FilePickerFileTypes.All
        ];
        string? path = await Dialogs.PickOpenFileAsync(LocalizationRegistry.Get("FileEnc.Picker_ImportKey"), filters);
        if (path == null || !CanModify()) return;

        using var work = Operations.Begin();
        IsBusy = true;
        try
        {
            KeyIvDto? dto = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 64 * 1024)
                    throw new InvalidDataException(LocalizationRegistry.Get("FileEnc.Msg_FileFormatError"));
                return JsonSerializer.Deserialize(stream, ViewStatesJsonContext.Default.KeyIvDto);
            });
            if (Operations.Stopping || IsDisposed) return;
            if (dto == null || string.IsNullOrEmpty(dto.Key) || string.IsNullOrEmpty(dto.Iv))
            {
                Notifications.ShowError(LocalizationRegistry.Get("FileEnc.Msg_FileFormatError"));
                return;
            }

            int? formatIndex = dto.Format switch
            {
                "text" => 0,
                "base64" => 1,
                "hex" => 2,
                _ => null
            };
            string format = dto.Format ?? GetSelectedKeyIvType();
            int bits = FileEncryptionService.ValidateKeyAndIv(dto.Key, dto.Iv, format);
            KeyLengthIndex = (bits - 128) / 64;
            if (formatIndex.HasValue) KeyIvTypeIndex = formatIndex.Value;

            Key = dto.Key;
            Iv = dto.Iv;
            _keyBackedUp = true;
            Notifications.ShowSuccess(LocalizationRegistry.Get("FileEnc.Msg_ImportSuccess", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            if (!Operations.Stopping && !IsDisposed)
                Notifications.ShowError(LocalizationRegistry.Get("FileEnc.Msg_ImportFail", ex.Message));
        }
        finally { IsBusy = false; }
    }

    private bool CanExportKeyIv()
        => CanModify() && !string.IsNullOrEmpty(Key) && !string.IsNullOrEmpty(Iv);

    private string GetSelectedKeyIvType() => KeyIvTypeIndex switch
    {
        0 => "text",
        1 => "base64",
        2 => "hex",
        _ => "text"
    };

    [RelayCommand(CanExecute = nameof(CanStartProcess))]
    private async Task StartEncrypt()
    {
        await ProcessAsync(true);
    }

    [RelayCommand(CanExecute = nameof(CanStartProcess))]
    private async Task StartDecrypt()
    {
        await ProcessAsync(false);
    }

    private bool CanStartProcess() => HasWork();

    private async Task ProcessAsync(bool encrypt, bool unfinishedOnly = false)
    {
        if (!CanStartProcess()) return;
        string key = Key;
        string iv = Iv;
        string format = GetSelectedKeyIvType();
        try
        {
            FileEncryptionService.ValidateKeyAndIv(key, iv, format);
        }
        catch (Exception ex)
        {
            Notifications.ShowWarn(LocalizationRegistry.Get("FileEnc.Msg_InvalidKey", ex.Message));
            return;
        }

        await RunBatchAsync(OutputDirectory, LocalizationRegistry.Get("FileEnc.Picker_SelectOutputDir"),
            path => OutputDirectory = path, Math.Min(4, Environment.ProcessorCount),
            item => encrypt ? item.FileName + ".enc" : StripEncExtension(item.FileName),
            item => item.Status = encrypt ? EncryptionFileStatus.Encrypting : EncryptionFileStatus.Decrypting,
            (input, output, progress, ct) => encrypt
                ? _fileEncryptionService.EncryptFileAsync(input, output, key, iv, progress, ct, format, overwrite: false)
                : _fileEncryptionService.DecryptFileAsync(input, output, key, iv, progress, ct, format, overwrite: false),
            unfinishedOnly: unfinishedOnly, onStarting: () => _lastEncrypt = encrypt,
            confirmStart: encrypt ? ct => ConfirmBackupAsync(new KeyIvDto(key, iv, format), ct) : null);
    }

    private static string StripEncExtension(string name)
    {
        if (!name.EndsWith(".enc", StringComparison.OrdinalIgnoreCase)) return name;
        string stem = name[..^4];
        return stem is "" or "." or ".." ? name + ".dec" : stem;
    }
}
