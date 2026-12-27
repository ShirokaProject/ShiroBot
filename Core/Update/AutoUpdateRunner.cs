using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;

namespace ShiroBot.Update;

internal sealed record OwnerUpdateCommand(UserReference Owner, bool HostOnly);

/// <summary>
/// Update the host first. After a restart, wait for the initial plugin load before checking staged
/// versions or continuing a host update with the remaining plugins and adapters.
/// </summary>
internal sealed class AutoUpdateRunner(
    CoreConfig config,
    ComponentAutoUpdater components,
    HostEventDispatcher eventDispatcher,
    HostPowerControl powerControl,
    OwnerNotifier notifier,
    SkippedMajorNotices skippedMajors,
    HostUpdateResume hostUpdateResume)
{
    public Task RunAsync(CancellationToken cancellationToken) => ExecuteAsync(null, cancellationToken);

    public Task RunCommandAsync(OwnerUpdateCommand command, CancellationToken cancellationToken) =>
        ExecuteAsync(null, cancellationToken, command);

    public Task ResumeAsync(CancellationToken cancellationToken)
    {
        return hostUpdateResume.Take() is { } state ? ExecuteAsync(state, cancellationToken) : Task.CompletedTask;
    }

    private async Task ExecuteAsync(HostUpdateResumeState? resume, CancellationToken cancellationToken,
        OwnerUpdateCommand? command = null)
    {
        var report = new AutoUpdateReport(config, notifier, skippedMajors, command?.Owner ?? resume?.RequestedBy);
        try
        {
            if (command is not null)
            {
                var label = command.HostOnly ? "主程序" : "插件和适配器";
                await notifier.ReplyToOwnerAsync(command.Owner, $"正在检查{label}更新…", cancellationToken)
                    .ConfigureAwait(false);
                if (command.HostOnly)
                {
                    if (!await UpdateHostAsync(report, cancellationToken).ConfigureAwait(false))
                        await report.SendAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (resume is not null)
            {
                await eventDispatcher.InitialPluginsReady.WaitAsync(cancellationToken).ConfigureAwait(false);
                await RecordRestartAsync(resume, report, cancellationToken).ConfigureAwait(false);

                // Only a scheduled host update continues with the scheduled components.
                if (resume.To is null || report.IsCommand)
                {
                    await report.SendAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else if (config.Update.Host && await UpdateHostAsync(report, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await UpdateComponentsAsync(report, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            report.Add((report.IsCommand ? "更新中断: " : "自动更新中断: ") + ex.Message, true);
            await report.SendAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task RecordRestartAsync(HostUpdateResumeState resume, AutoUpdateReport report,
        CancellationToken cancellationToken)
    {
        report.RecordRestart(resume);
        // Staged replacements can accumulate across scheduled runs and commands by different owners.
        foreach (var batch in (resume.Staged ?? []).GroupBy(item => item.RequestedBy))
        {
            if (batch.Key == report.RequestedBy)
            {
                components.ReportStaged(report, batch);
                continue;
            }

            var separate = new AutoUpdateReport(config, notifier, skippedMajors, batch.Key);
            separate.RecordComponentRestart();
            components.ReportStaged(separate, batch);
            await separate.SendAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UpdateComponentsAsync(AutoUpdateReport report, CancellationToken cancellationToken)
    {
        var (pending, retained) = await components.UpdateAsync(report, cancellationToken).ConfigureAwait(false);
        var retainedNames = string.Join("、", retained);
        if (pending.Count == 0 && (retained.Count == 0 || !config.Update.RestartOnPending))
        {
            if (retained.Count > 0)
                report.Add($"{retainedNames} 的旧版本程序集未能释放，新版本已在运行，建议重启宿主释放内存。", true, OwnerNotificationKind.PluginUpdate);
            BotLog.Info(report.IsCommand ? "插件和适配器更新完成。" : "自动更新完成。");
            await report.SendAsync(cancellationToken, "暂无可更新的插件或适配器。").ConfigureAwait(false);
            return;
        }

        if (pending.Count > 0)
        {
            // Recorded either way, so whichever restart applies them, automatic or by hand, reports how they came up.
            hostUpdateResume.AddStaged(pending);
            var names = string.Join("、", pending.Select(item => $"{item.Label} {item.To}"));
            if (!config.Update.RestartOnPending)
            {
                if (retained.Count > 0)
                    report.Add($"{retainedNames} 的旧版本程序集未能释放，新版本已在运行，建议重启宿主释放内存。", true, OwnerNotificationKind.PluginUpdate);
                report.Add($"{names} 无法热替换，新版本已暂存，需要重启宿主完成更新，重启后会发送更新结果。", true, AutoUpdateReport.KindOf(pending));
                await report.SendAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            report.Add($"{names} 无法热替换，新版本已暂存，正在重启宿主完成更新…", true, AutoUpdateReport.KindOf(pending));
        }

        if (retained.Count > 0)
            report.Add($"{retainedNames} 的旧版本程序集未能释放，新版本已在运行，正在重启宿主释放内存…", true, OwnerNotificationKind.PluginUpdate);
        await report.SendAsync(cancellationToken).ConfigureAwait(false);
        var restart = powerControl.Restart();
        if (restart.Ok) return;
        var failure = "自动重启失败，请手动重启宿主: " + restart.Message;
        BotLog.Error(failure);
        await report.SendMessageAsync(failure, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns true when the host is restarting into a new version.</summary>
    private async Task<bool> UpdateHostAsync(AutoUpdateReport report, CancellationToken cancellationToken)
    {
        try
        {
            var check = await HostSelfUpdater.CheckAsync(config.HostUpdateRepository, cancellationToken)
                .ConfigureAwait(false);
            if (!check.UpdateAvailable)
            {
                if (report.IsCommand)
                    report.Add(check.Reason ?? $"主程序当前版本 {check.CurrentVersion}，暂无可用更新。",
                        check.Reason is not null, OwnerNotificationKind.HostUpdate);
                return false;
            }
            if (report.SkipMajor("host", "主程序", check.CurrentVersion, check.LatestVersion ?? "", OwnerNotificationKind.HostUpdate)) return false;
            if (!check.CanApply)
            {
                report.Add($"主程序有新版本 {check.LatestVersion}，但无法自动更新: {check.Reason}", true, OwnerNotificationKind.HostUpdate);
                return false;
            }

            // The update restarts the host, so the owners hear about it first; the restarted host reports the
            // outcome and updates plugins and adapters from there.
            var resumes = !report.IsCommand && (config.Update.Plugins || config.Update.Adapters);
            report.Add($"主程序 {check.CurrentVersion} → {check.LatestVersion}，正在更新并重启" +
                   (resumes ? "，插件和适配器会在重启后一起更新…" : "…"), false, OwnerNotificationKind.HostUpdate);
            await report.SendAsync(cancellationToken).ConfigureAwait(false);
            hostUpdateResume.BeginHostUpdate(check.CurrentVersion, check.LatestVersion!, check.ReleaseNotes,
                check.ReleaseUrl, report.RequestedBy);
            var result = await HostSelfUpdater.ApplyAsync(check.AssetDownloadUrl!, powerControl, cancellationToken)
                .ConfigureAwait(false);
            if (result.Ok)
            {
                BotLog.Info($"主程序已更新到 {check.LatestVersion}: {result.Message}");
                return true;
            }

            hostUpdateResume.CancelHostUpdate();
            report.Add("主程序自动更新失败: " + result.Message, true, OwnerNotificationKind.HostUpdate);
            return false;
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            hostUpdateResume.CancelHostUpdate();
            report.Add("主程序自动更新失败: " + ex.Message, true, OwnerNotificationKind.HostUpdate);
            return false;
        }
    }

    /// <summary>
    ///     Only a run that was itself cancelled counts. A timeout inside one update also surfaces as a cancellation
    ///     exception, and must be reported as that update's failure instead of silently ending the whole run.
    /// </summary>
    internal static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
    {
        return exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
    }
}
