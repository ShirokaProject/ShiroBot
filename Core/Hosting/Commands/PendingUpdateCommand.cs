using ShiroBot.SDK.Plugin;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Commands;

internal static class PendingUpdateCommand
{
    /// <summary>Nothing or "check" looks for updates; "confirm|cancel &lt;ID&gt;" handles one waiting for this target.</summary>
    public static async Task<string> HandleAsync(UpdateTarget target, string[] arguments,
        Func<Task<string>> check)
    {
        var command = target == UpdateTarget.Host ? "update" : "plugin update";
        var action = arguments.Length > 0 ? arguments[0].ToLowerInvariant() : "check";
        if (action == "check") return await check().ConfigureAwait(false);
        if (action is not ("confirm" or "cancel") || arguments.Length < 2)
            return $"用法: {command} [confirm|cancel <ID>]";

        var pending = Updater.GetPendingUpdates().FirstOrDefault(item =>
            item.Target == target && string.Equals(item.Id, arguments[1], StringComparison.OrdinalIgnoreCase));
        if (pending is null) return $"没有待确认的{(target == UpdateTarget.Host ? "主程序" : "插件")}更新 {arguments[1]}。";
        if (action == "cancel") return Updater.CancelUpdate(pending.Id) ? "已取消更新请求。" : "未找到该更新请求。";

        try
        {
            return await Updater.ConfirmUpdateAsync(pending.Id).ConfigureAwait(false) ? "已执行更新任务。" : "未找到该更新请求。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "更新执行失败: " + ex.Message;
        }
    }

    public static IEnumerable<CH.ConsoleCommandOption> BuildCompletions(UpdateTarget target,
        string command)
    {
        var pending = Updater.GetPendingUpdates().Where(item => item.Target == target).ToArray();
        if (pending.Length == 0) yield break;

        yield return new CH.ConsoleCommandOption($"{command} confirm", "执行待确认的更新: <ID>");
        yield return new CH.ConsoleCommandOption($"{command} cancel", "取消待确认的更新: <ID>");
        foreach (var item in pending)
        {
            var text = $"{item.Name} {item.CurrentVersion} → {item.LatestVersion}";
            yield return new CH.ConsoleCommandOption($"{command} confirm {item.Id}", "执行更新: " + text);
            yield return new CH.ConsoleCommandOption($"{command} cancel {item.Id}", "取消更新: " + text);
        }
    }
}
