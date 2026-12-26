using FancyToolAva.Services;

namespace FancyToolAva.Cli.Commands;

internal static class MiscCommands
{
    public static void Register(Dictionary<string, Func<CliContext, Task<int>>> map)
    {
        map["ffmpeg info"] = FfmpegInfoAsync;
        map["skill install"] = ctx => SkillAsync(ctx, install: true);
        map["skill print"] = SkillPrintAsync;
        map["skill uninstall"] = ctx => SkillAsync(ctx, install: false);
    }

    private static async Task<int> FfmpegInfoAsync(CliContext ctx)
    {
        var service = ctx.Get<IFfmpegService>();
        bool available = await service.ValidateAsync(ctx.CancellationToken).ConfigureAwait(false);
        if (ctx.Json)
        {
            ctx.WriteJson(new
            {
                available,
                error = service.LastError,
                version = service.VersionInfo,
                videoEncoders = service.AvailableVideoEncoders,
                audioEncoders = service.AvailableAudioEncoders,
            });
        }
        else
        {
            ctx.WriteResult(
                $"{(ctx.Zh ? "可用" : "Available")}: {available}\n" +
                $"{(ctx.Zh ? "版本" : "Version")}: {service.VersionInfo ?? "-"}\n" +
                $"{(ctx.Zh ? "视频编码器" : "Video encoders")}: {string.Join(", ", service.AvailableVideoEncoders)}\n" +
                $"{(ctx.Zh ? "音频编码器" : "Audio encoders")}: {string.Join(", ", service.AvailableAudioEncoders)}" +
                (available ? string.Empty : $"\n{service.LastError}"));
        }
        return available ? 0 : 1;
    }

    private static async Task<int> SkillAsync(CliContext ctx, bool install)
    {
        IReadOnlyList<SkillAgentTarget>? agents = ParseAgents(ctx);
        bool agentsMd = ctx.Args.GetBool("--agents-md");
        IReadOnlyList<SkillInstallResult> results = install
            ? await SkillInstaller.InstallAsync(agents, agentsMd, ctx.Zh, ctx.Args.GetBool("--force"), ctx.CancellationToken).ConfigureAwait(false)
            : await SkillInstaller.UninstallAsync(agents, agentsMd, ctx.Zh, ctx.CancellationToken).ConfigureAwait(false);
        if (ctx.Json)
        {
            ctx.WriteJson(results.Select(r => new { target = r.Target, path = r.Path, changed = r.Changed, success = r.Success, message = r.Message }));
        }
        else
        {
            foreach (SkillInstallResult result in results)
            {
                if (!result.Success) ctx.Error($"{result.Target} {result.Path} - {result.Message}");
                else ctx.WriteResult($"{result.Target} {result.Path} - {result.Message}");
            }
        }
        return results.All(result => result.Success) ? 0 : 1;
    }

    private static async Task<int> SkillPrintAsync(CliContext ctx)
    {
        string content = CommandCatalog.RenderSkillMarkdown(ctx.Zh);
        await ctx.WriteOutputAsync(content, null).ConfigureAwait(false);
        return 0;
    }

    /// <summary>解析 --agent：缺省或 all 表示全部；否则为逗号分隔的短名列表，未知名抛用法错误。</summary>
    private static IReadOnlyList<SkillAgentTarget>? ParseAgents(CliContext ctx)
    {
        string value = ctx.Args.Get("--agent", "all")!.Trim();
        if (string.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
            return null;
        var resolved = new List<SkillAgentTarget>();
        foreach (string name in value.Split(',', StringSplitOptions.TrimEntries))
        {
            SkillAgentTarget? agent = SkillInstaller.ResolveAgent(name);
            if (agent is null)
                throw new CliUsageException(
                    $"{(ctx.Zh ? "未知的 agent" : "Unknown agent")}: {name}. " +
                    $"{(ctx.Zh ? "允许值" : "Allowed")}: all, {string.Join(", ", SkillInstaller.Agents.Select(a => a.Name))}");
            if (!resolved.Contains(agent))
                resolved.Add(agent);
        }
        return resolved;
    }
}
