using CommunityToolkit.Mvvm.Input;
using FancyToolAva.Algorithms;
using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

public partial class Base64ViewModel : TextToolViewModelBase, IViewState
{
    private readonly Base64Encryption _encryption = new();

    public Base64ViewModel(IViewStateService viewStateService, INotificationService notifications)
        : base(notifications) => viewStateService.Register(this);

    string IViewState.ViewName => "base64View";

    object IViewState.CaptureState() => new Base64ViewState { InputText = InputText };

    void IViewState.RestoreState(object state)
    {
        if (state is Base64ViewState s)
        {
            InputText = s.InputText;
            OutputText = string.Empty;
        }
    }

    protected override void NotifyCommands()
    {
        EncodeCommand.NotifyCanExecuteChanged();
        DecodeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanUseInput))]
    private Task Encode()
    {
        if (!CanUseInput()) return Task.CompletedTask;
        string input = InputText;
        return RunWorkerAsync(() => _encryption.Encrypt(input), result => OutputText = result, "Base64.Msg_EncodeFailed");
    }

    [RelayCommand(CanExecute = nameof(CanUseOutput))]
    private Task Decode()
    {
        if (!CanUseOutput()) return Task.CompletedTask;
        string input = OutputText;
        return RunWorkerAsync(() => _encryption.Decrypt(input), result =>
        {
            if (result.Length == 0) Notifications.ShowWarn(LocalizationRegistry.Get("Base64.Msg_DecodeFailed"));
            else InputText = result;
        }, "Base64.Msg_DecodeFailed", warn: true);
    }
}
