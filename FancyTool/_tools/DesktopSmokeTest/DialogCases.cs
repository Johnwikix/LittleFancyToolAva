using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FancyToolAva;
using FancyToolAva.Cli;
using FancyToolAva.Models;
using FancyToolAva.Services;
using FancyToolAva.Views;
using FancyToolAva.ViewModels;
using FluentAvalonia.UI.Controls;

namespace DesktopSmokeTest;

internal static partial class Program
{
    private static async Task KeyDialogAsync(App app, MainWindow window, FileEncryptionViewModel vm)
    {
        var dialogs = app.TryGetService<ContentDialogService>()!;
        string dir = Directory.CreateDirectory(Path.Combine(_root, "key-check")).FullName;
        string input = CreateFile(dir, "input", "plain");
        vm.OutputDirectory = dir;
        vm.FileItems.Add(new(input));
        var run = vm.StartEncryptCommand.ExecuteAsync(null);
        var prompt = await CurrentDialogAsync(dialogs);
        Check(vm.IsBusy && !vm.GenerateKeyCommand.CanExecute(null) &&
              prompt.DefaultButton == FAContentDialogButton.Close &&
              prompt.Title?.ToString() == LocalizationRegistry.Get("FileEnc.Backup_Title"),
            "key confirmation default or guard");
        SaveWindow(window, "Dark-KeyBackup");
        prompt.Hide();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!vm.IsBusy && Directory.GetFiles(dir).Single() == input, "dismissed prompt encrypted");
        _runs++;
        Console.WriteLine("PASS dismissal of unsaved key prompt preserves queue and files");
        run = vm.StartEncryptCommand.ExecuteAsync(null);
        prompt = await CurrentDialogAsync(dialogs);
        var confirm = prompt.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, prompt.SecondaryButtonText));
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Check(vm.CompletedCount == 1 && File.Exists(vm.FileItems[0].OutputPath), "confirmation did not encrypt");
        await DismissNoticeAsync(dialogs, await CurrentDialogAsync(dialogs));
        vm.ClearListCommand.Execute(null);
        _runs++;
        Console.WriteLine("PASS explicit confirmation starts one real encryption with no key auto-save");
    }

    private static async Task DialogCasesAsync(App app, MainWindow window)
    {
        var dialogs = app.TryGetService<ContentDialogService>()!;
        var notices = app.TryGetService<INotificationService>()!;
        var files = app.TryGetService<FileService>()!;
        var model = app.TryGetService<AppObserveModel>()!;
        string? previous = Environment.GetEnvironmentVariable("FANCYTOOL_SKILL_HOME");
        string root = Path.Combine(_root, "local-tools");
        try
        {
            Environment.SetEnvironmentVariable("FANCYTOOL_SKILL_HOME", root);
            Check(SkillInstaller.UserHome == root && Path.IsPathFullyQualified(root), "skill home isolation");
            var skipped = new CliSkillPromptService(model, files, dialogs, notices);
            var first = skipped.OfferAsync();
            Check(first == skipped.OfferAsync(), "duplicate prompt");
            var prompt = await CurrentDialogAsync(dialogs);
            Check(prompt.DefaultButton == FAContentDialogButton.Close, "unexpected installation on Enter");
            Check(prompt.Content is ScrollViewer scroll && scroll.Bounds.Height <= window.ClientSize.Height - 240,
                "skill list taller than window");
            SaveWindow(window, "Dark-OptionalSkills");
            var skip = prompt.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, prompt.CloseButtonText));
            skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(120);
            Check(!Directory.Exists(root) && model.Preferences.CliSkillPromptCompleted && dialogs.Active == null,
                "skip wrote files, repeated or not remembered");
            _runs++;
            Console.WriteLine("PASS optional setup is single, scrollable, defaults to skip and opens no follow-up");

            model.Preferences.CliSkillPromptCompleted = false;
            var dismissed = new CliSkillPromptService(model, files, dialogs, notices);
            var dismissing = dismissed.OfferAsync();
            (await CurrentDialogAsync(dialogs)).Hide();
            await dismissing.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!model.Preferences.CliSkillPromptCompleted && !Directory.Exists(root), "host dismissal counted as skip");
            _runs++;
            Console.WriteLine("PASS dismissing a prompt without a click keeps setup pending");

            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, ".claude"), "personal");
            var partial = new CliSkillPromptService(model, files, dialogs, notices);
            var run = partial.OfferAsync();
            (await CurrentDialogAsync(dialogs)).Hide(FAContentDialogResult.Primary);
            await run.WaitAsync(TimeSpan.FromSeconds(8));
            var warning = await CurrentDialogAsync(dialogs);
            Check(!model.Preferences.CliSkillPromptCompleted &&
                  warning.Title?.ToString() == LocalizationRegistry.Get("Dialog.Title_Warning") &&
                  !File.Exists(SkillInstaller.AgentsFilePath) &&
                  File.ReadAllText(Path.Combine(root, ".claude")) == "personal" &&
                  SkillInstaller.Agents.Count(a => File.Exists(Path.Combine(root, a.SkillDirectory, "SKILL.md"))) == 5,
                "partial setup overwrote files, was silent or marked completed");
            await DismissNoticeAsync(dialogs, warning);
            _runs++;
            Console.WriteLine("PASS optional setup partial result preserves conflict, creates 5 files and permits retry");

            File.Move(Path.Combine(root, ".claude"), Path.Combine(root, "backup.txt"));
            var retry = new CliSkillPromptService(model, files, dialogs, notices);
            run = retry.OfferAsync();
            (await CurrentDialogAsync(dialogs)).Hide(FAContentDialogResult.Secondary);
            await run.WaitAsync(TimeSpan.FromSeconds(8));
            var success = await CurrentDialogAsync(dialogs);
            Check(model.Preferences.CliSkillPromptCompleted &&
                  File.Exists(SkillInstaller.AgentsFilePath) &&
                  SkillInstaller.Agents.All(a => File.Exists(Path.Combine(root, a.SkillDirectory, "SKILL.md"))),
                "retry did not finish setup");
            await DismissNoticeAsync(dialogs, success);
            _runs++;
            Console.WriteLine("PASS optional setup retry writes missing skill and Qoder managed block inside test root");

            await Task.Run(() =>
            {
                for (int i = 0; i < 200; i++) notices.ShowWarn("Same event");
                notices.ShowInfo("Second event");
            });
            var firstNotice = await CurrentDialogAsync(dialogs);
            Check(firstNotice.Title?.ToString() == LocalizationRegistry.Get("Dialog.Title_Warning"), "missing warning");
            firstNotice.Hide();
            var secondNotice = await CurrentDialogAsync(dialogs, firstNotice);
            Check(secondNotice.Title?.ToString() == LocalizationRegistry.Get("Dialog.Title_Info"), "notification order");
            await DismissNoticeAsync(dialogs, secondNotice);
            _runs++;
            Console.WriteLine("PASS desktop deduplicates 200 worker notifications, then displays distinct notice");

            model.Preferences.CliSkillPromptCompleted = false;
            var exiting = app.TryGetService<CliSkillPromptService>()!;
            var interrupted = exiting.OfferAsync();
            await CurrentDialogAsync(dialogs);
            notices.ShowInfo("Discard after closing");
            await exiting.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await interrupted;
            await Task.Delay(120);
            Check(dialogs.Active == null && !model.Preferences.CliSkillPromptCompleted, "shutdown counted as explicit skip");
            _runs++;
            Console.WriteLine("PASS closing optional prompt discards queued dialogs and preserves incomplete status");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FANCYTOOL_SKILL_HOME", previous);
        }
    }

    private static async Task<FAContentDialog> CurrentDialogAsync(ContentDialogService dialogs, FAContentDialog? previous = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 5)
        {
            await Task.Delay(30);
            if (dialogs.Active is { } current && current != previous)
            {
                await Task.Delay(230);
                return current;
            }
        }
        throw new TimeoutException("No active dialog");
    }

    private static async Task DismissNoticeAsync(ContentDialogService dialogs, FAContentDialog notice)
    {
        notice.Hide();
        for (int i = 0; i < 100 && dialogs.Active == notice; i++) await Task.Delay(30);
        await Task.Delay(100);
        Check(dialogs.Active == null, "extra dialog or failed to close");
    }
}
