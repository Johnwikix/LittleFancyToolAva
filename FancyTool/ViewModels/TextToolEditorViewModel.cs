using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Services;
using FancyToolAva.Utils;

namespace FancyToolAva.ViewModels;

public sealed partial class TextToolEditorViewModel : ViewModelBase
{
    private const int PreviewThreshold = 4_096;
    private const int PreviewEdge = 256;
    private readonly TextToolViewModelBase _owner;

    internal TextToolEditorViewModel(TextToolViewModelBase owner) => _owner = owner;

    public string Text
    {
        get;
        internal set
        {
            value ??= string.Empty;
            bool wasEmpty = field.Length == 0;
            bool wasPreview = IsPreview;
            if (!SetProperty(ref field, value)) return;
            _owner.TextChanged(this, wasEmpty != (field.Length == 0));
            if (IsPreview != wasPreview)
            {
                OnPropertyChanged(nameof(IsPreview));
                NotifyCommands();
            }
            if (IsPreview) OnPropertyChanged(nameof(Preview));
            if (!IsPreview || !wasPreview) OnPropertyChanged(nameof(EditableText));
        }
    } = string.Empty;

    public bool IsPreview => Text.Length > PreviewThreshold;

    public string EditableText
    {
        get => IsPreview ? string.Empty : Text;
        set
        {
            if (!IsPreview && _owner.CanEdit) Text = value;
        }
    }

    public string Preview
    {
        get
        {
            if (!IsPreview) return string.Empty;
            int startLength = char.IsHighSurrogate(Text[PreviewEdge - 1]) ? PreviewEdge - 1 : PreviewEdge;
            int endStart = Text.Length - PreviewEdge;
            if (char.IsLowSurrogate(Text[endStart])) endStart++;
            return string.Concat(Text.AsSpan(0, startLength), "\n…\n", Text.AsSpan(endStart));
        }
    }

    private bool CanManagePreview() => IsPreview && _owner.CanRun();

    internal void NotifyCommands()
    {
        ClearCommand.NotifyCanExecuteChanged();
        CopyAllCommand.NotifyCanExecuteChanged();
        ReplaceAllCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanManagePreview))]
    private void Clear()
    {
        if (CanManagePreview()) Text = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanManagePreview))]
    private Task CopyAll()
    {
        if (!CanManagePreview()) return Task.CompletedTask;
        string text = Text;
        return _owner.RunOperationAsync(_ => ClipboardHelper.TrySetTextAsync(text), copied =>
        {
            if (copied) _owner.Notifications.ShowSuccess(LocalizationRegistry.Get("Img2Base64.Msg_Copied"));
            else _owner.Notifications.ShowError(LocalizationRegistry.Get("Img2Base64.Msg_ClipboardFail"));
        }, "Img2Base64.Msg_ClipboardFail");
    }

    [RelayCommand(CanExecute = nameof(CanManagePreview))]
    private Task ReplaceAll() => !CanManagePreview() ? Task.CompletedTask :
        _owner.RunOperationAsync(ClipboardHelper.ReadTextAsync, text =>
        {
            if (string.IsNullOrEmpty(text))
                _owner.Notifications.ShowWarn(LocalizationRegistry.Get("Img2Base64.Msg_ClipboardNoText"));
            else Text = text;
        }, "Img2Base64.Msg_ClipboardFail");

    internal Task PasteAsync(int start, int end, Action<string> insertShortText)
    {
        if (IsPreview || !_owner.CanRun()) return Task.CompletedTask;
        string original = Text;
        if (start < 0 || end < start || end > original.Length) return Task.CompletedTask;
        return _owner.RunOperationAsync(async ct =>
        {
            string? pasted = await ClipboardHelper.ReadTextAsync(ct);
            if (string.IsNullOrEmpty(pasted) || (long)original.Length - (end - start) + pasted.Length <= PreviewThreshold)
                return (Preview: false, Value: pasted);

            // 长文本在进入排版控件前截获。全选替换直接交接剪贴板字符串，部分替换只拼接一次。
            string full = end - start == original.Length ? pasted : await Task.Run(() =>
                string.Concat(original.AsSpan(0, start), pasted, original.AsSpan(end)), ct);
            return (Preview: true, Value: full);
        }, result =>
        {
            if (string.IsNullOrEmpty(result.Value))
                _owner.Notifications.ShowWarn(LocalizationRegistry.Get("Img2Base64.Msg_ClipboardNoText"));
            else if (result.Preview) Text = result.Value;
            else insertShortText(result.Value);
        }, "Img2Base64.Msg_ClipboardFail", keepEditorEnabled: true);
    }
}
