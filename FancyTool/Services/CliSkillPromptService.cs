using FancyToolAva.Cli;
using FancyToolAva.Models;
using FluentAvalonia.UI.Controls;
using Serilog;

namespace FancyToolAva.Services;

/// <summary>首次许可检查通过后才提供技能安装。未选择、取消或部分失败时不标记安装完成。</summary>
public sealed class CliSkillPromptService(AppObserveModel app, FileService files, ContentDialogService dialogs,
    INotificationService notifications) : IShutdownParticipant
{
    private bool _stopping;
    private Task? _prompt;
    private CancellationTokenSource? _install;

    internal Task OfferAsync()
    {
        if (_stopping || !dialogs.CanShow || app.Preferences.CliSkillPromptCompleted) return Task.CompletedTask;
        return _prompt ??= PromptAsync();
    }

    public Task StopAsync()
    {
        if (_stopping) return _prompt ?? Task.CompletedTask;
        _stopping = true;
        dialogs.Detach();
        _install?.Cancel();
        return _prompt ?? Task.CompletedTask;
    }

    private async Task PromptAsync()
    {
        try
        {
            var preferences = app.Preferences;
            var targets = string.Join("\n", SkillInstaller.Agents.Select(a =>
                $"{a.Title}  {Path.Combine(SkillInstaller.UserHome, a.SkillDirectory, "SKILL.md")}"));
            string message = LocalizationRegistry.Get("SkillPrompt.Message", targets, SkillInstaller.AgentsFilePath);
            var dialog = new FAContentDialog
            {
                Title = LocalizationRegistry.Get("SkillPrompt.Title"),
                Content = dialogs.MessageBody(message),
                PrimaryButtonText = LocalizationRegistry.Get("SkillPrompt.Button_Skill"),
                SecondaryButtonText = LocalizationRegistry.Get("SkillPrompt.Button_Both"),
                CloseButtonText = LocalizationRegistry.Get("SkillPrompt.Button_NotNow"),
                // 不让启动时的回车意外改写六个外部工具的用户目录。
                DefaultButton = FAContentDialogButton.Close
            };
            // 宿主关闭弹层与用户点「暂不」都会返回 None。只记录用户明确做出的选择。
            bool skipped = false;
            dialog.CloseButtonClick += (_, _) => skipped = true;
            var result = await dialogs.ShowAsync(dialog);
            if (_stopping || !dialogs.CanShow || (result == FAContentDialogResult.None && !skipped)) return;

            if (result is FAContentDialogResult.Primary or FAContentDialogResult.Secondary)
            {
                using var install = new CancellationTokenSource();
                _install = install;
                bool agentsMd = result == FAContentDialogResult.Secondary;
                bool zh = preferences.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                IReadOnlyList<SkillInstallResult> installed;
                try
                {
                    installed = await Task.Run(() => SkillInstaller.InstallAsync(agents: null,
                        includeQoderAgentsMd: agentsMd, zh, force: false, ct: install.Token), install.Token);
                }
                finally { _install = null; }
                if (_stopping || !dialogs.CanShow) return;

                var changed = installed.Where(r => r.Changed).Select(r => r.Path).ToArray();
                var failures = installed.Where(r => !r.Success).Select(r => $"{r.Path} · {r.Message}").ToArray();
                if (failures.Length > 0)
                {
                    notifications.ShowWarn(LocalizationRegistry.Get("SkillPrompt.Msg_PartialFailed",
                        changed.Length, failures.Length, string.Join("\n", failures)));
                    return;
                }
                if (changed.Length > 0)
                    notifications.ShowSuccess(LocalizationRegistry.Get("SkillPrompt.Msg_Installed", string.Join("\n", changed)));
                else
                    notifications.ShowInfo(LocalizationRegistry.Get("SkillPrompt.Msg_UpToDate"));
            }

            // 明确选择「暂不」同样只询问一次。保存这个偏好不需要遍历或保存其它工具的输入。
            preferences.CliSkillPromptCompleted = true;
            try { files.SaveState(app); }
            catch (Exception ex) { Log.Warning(ex, "保存 CLI 技能提示状态失败，退出时将重试"); }
        }
        catch (OperationCanceledException) when (_stopping) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "首次 CLI 技能安装未完成");
            if (!_stopping) notifications.ShowError(LocalizationRegistry.Get("SkillPrompt.Msg_InstallFailed", ex.Message));
        }
    }
}
