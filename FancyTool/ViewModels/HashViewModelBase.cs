using FancyToolAva.Models.ViewStates;
using FancyToolAva.Services;

namespace FancyToolAva.ViewModels;

public abstract class HashViewModelBase(INotificationService notifications)
    : AlgorithmToolViewModelBase<HashViewState>(notifications)
{
    public int CaseIndex
    {
        get;
        set
        {
            if (SetIndex(ref field, value, Cases.Length)) OutputText = string.Empty;
        }
    }

    public string[] Cases { get; } = ["UPPER", "lower"];

    protected override void OnInputChanged() => OutputText = string.Empty;
}
