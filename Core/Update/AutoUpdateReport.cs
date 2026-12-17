using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Update;

/// <summary>One run's notifications, including any results carried over from the preceding restart.</summary>
internal sealed class AutoUpdateReport(CoreConfig config, OwnerNotify notifyOwners, SkippedMajorNotices skippedMajors)
{
    // Each line carries its kind, so the summary leaves out the kinds whose notifications are turned off.
    private readonly List<(OwnerNotificationKind Kind, string Text)> _report = [];
    private readonly List<(OwnerNotificationKind Kind, string Text)> _updated = [];

    // Set while resuming after a restart, so the summary leads with how the restart went.
    private string? _hostLine;
    private string? _hostNotes;
    private string _updatedHeading = UpdatedHeading;
    private string? _failedHeading;

    private const string UpdatedHeading = "以下插件和适配器已更新：";

    // The host's release notes go into the success report, cut at this length with a link to the release.
    private const int HostNotesLimit = 1500;

    public void RecordRestart(HostUpdateResumeState state)
    {
        if (state.To is not { } target)
        {
            if (state.Staged is not { Count: > 0 }) return;
            _updatedHeading = "重启完成，" + UpdatedHeading;
            _failedHeading = "重启完成，但以下更新没有成功：";
            return;
        }

        var current = HostSelfUpdater.CurrentVersion;
        var updated = !Updater.IsNewerVersion(target, current);
        _hostLine = updated
            ? $"主程序已从 {state.From} 更新到 {current}，更新成功。"
            : $"主程序重启后仍是 {current}，更新到 {target} 没有生效，请检查宿主日志。";
        if (updated) _updatedHeading = "以下插件和适配器也一并更新了：";
        if (updated) _hostNotes = ReleaseNotesText.ToPlain(state.ReleaseNotes, HostNotesLimit, state.ReleaseUrl);
        if (updated) BotLog.Info(_hostLine);
        else BotLog.Warning(_hostLine);
    }

    /// <summary>
    ///     True when this update is a major upgrade that must be applied by hand. The owners hear about each skipped
    ///     version once; later runs only log it.
    /// </summary>
    public bool SkipMajor(string key, string label, string current, string latest, OwnerNotificationKind kind)
    {
        if (!config.Update.SkipMajor || !AutoUpdatePolicy.IsMajorUpgrade(current, latest)) return false;
        var message = $"{label} 有新的大版本 {current} → {latest}，可能包含不兼容的变化，未自动更新，请确认后手动更新。";
        if (skippedMajors.ShouldNotify(key, latest)) Add(message, true, kind);
        else BotLog.Info(message);
        return true;
    }

    public void Add(string message, bool warning = false,
        OwnerNotificationKind kind = OwnerNotificationKind.General)
    {
        if (warning) BotLog.Warning(message);
        else BotLog.Info(message);
        _report.Add((kind, message));
    }

    /// <summary>Records a plugin or adapter that is now running its new version.</summary>
    public void Updated(string label, string from, string to, OwnerNotificationKind kind)
    {
        BotLog.Info($"{label} 已从 {from} 更新到 {to}");
        _updated.Add((kind, $"{label} {from} → {to}"));
    }

    public static OwnerNotificationKind KindOf(StagedComponentUpdate item)
    {
        return item.Kind == StagedComponentUpdate.Adapter
            ? OwnerNotificationKind.AdapterUpdate
            : OwnerNotificationKind.PluginUpdate;
    }

    // A restart for staged plugins and adapters together is reported when either kind is on.
    public static OwnerNotificationKind KindOf(IReadOnlyCollection<StagedComponentUpdate> items)
    {
        var kinds = items.Select(KindOf).Distinct().ToArray();
        return kinds.Length == 1 ? kinds[0] : OwnerNotificationKind.General;
    }

    private void ResetReport()
    {
        _report.Clear();
        _updated.Clear();
        _hostLine = null;
        _hostNotes = null;
        _updatedHeading = UpdatedHeading;
        _failedHeading = null;
    }

    /// <summary>
    ///     Sends what has happened since the last report to the owners, if anything: the host update first when this
    ///     run resumed one, then the plugins and adapters that were updated, then everything else.
    /// </summary>
    public async Task SendAsync(CancellationToken cancellationToken)
    {
        // Lines of kinds turned off in [notifications] are left out; with nothing left, nothing is sent.
        var hostLine = OwnerNotifier.IsEnabled(config, OwnerNotificationKind.HostUpdate) ? _hostLine : null;
        var hostNotes = hostLine is null ? null : _hostNotes;
        var updated = _updated.Where(line => OwnerNotifier.IsEnabled(config, line.Kind)).Select(line => line.Text)
            .ToArray();
        var report = _report.Where(line => OwnerNotifier.IsEnabled(config, line.Kind)).Select(line => line.Text)
            .ToArray();
        var updatedHeading = _updatedHeading;
        var failedHeading = _failedHeading;
        ResetReport();
        if (hostLine is null && updated.Length == 0 && report.Length == 0) return;
        var lines = new List<string> { "【ShiroBot 自动更新】" };
        if (hostLine is not null) lines.Add(hostLine);
        if (hostNotes is not null) lines.Add("更新内容：\n" + hostNotes);
        if (updated.Length > 0)
        {
            lines.Add(updatedHeading);
            lines.AddRange(updated.Select(line => "· " + line));
        }

        if (report.Length > 0)
        {
            if (lines.Count > 1) lines.Add("另外：");
            else if (failedHeading is not null) lines.Add(failedHeading);
            lines.AddRange(report.Select(line => "· " + line));
        }

        await notifyOwners(string.Join("\n", lines), null, cancellationToken).ConfigureAwait(false);
    }
}
