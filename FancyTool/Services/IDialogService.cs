namespace FancyToolAva.Services;

public enum FileKeyBackupChoice
{
    Cancel,
    Export,
    AlreadySaved
}

public interface IDialogService
{
    Task<TResult?> ShowDialogAsync<TResult>(object viewModel) where TResult : class;
    Task<FileKeyBackupChoice> ConfirmFileKeyBackupAsync();
}
