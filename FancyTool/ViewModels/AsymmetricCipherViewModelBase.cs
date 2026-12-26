using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

public abstract class AsymmetricCipherViewModelBase(INotificationService notifications)
    : AlgorithmToolViewModelBase<AsymmetricCipherViewState>(notifications)
{
    public string PublicKey
    {
        get;
        set => SetOption(ref field, value ?? string.Empty);
    } = string.Empty;

    public string PrivateKey
    {
        get;
        set => SetOption(ref field, value ?? string.Empty);
    } = string.Empty;
}
