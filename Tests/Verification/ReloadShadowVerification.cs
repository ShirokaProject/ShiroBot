using ShiroBot.Plugins.Loading;

namespace ShiroBot.Verification;

/// <summary>
///     重载快照只复制加载需要的文件。组件目录里的数据（会话、缓存、日志）可能被另一个正在运行的实例独占打开，
///     复制它会让新实例启动失败；也可能有几个 GB，不该每次加载都复制。
/// </summary>
internal static class ReloadShadowVerification
{
    public static void Run()
    {
        string[] load = ["a/Adapter.dll", "a/Adapter.pdb", "a/runtimes/osx/native/libx.dylib", "a/runtimes/linux/native/libx.so",
            "a/Adapter.deps.json", "a/Adapter.runtimeconfig.json", "a/X.DLL"];
        string[] data = ["a/config.toml", "a/mtproto/1/session.dat", "a/mtproto/wtelegram.log", "a/file-downloads/big.mp4", "a/peers.json"];
        foreach (var path in load)
            if (!ReloadShadow.IsLoadFile(path)) throw new Exception($"重载快照漏掉了加载文件 {path}。");
        foreach (var path in data)
            if (ReloadShadow.IsLoadFile(path)) throw new Exception($"重载快照不应复制数据文件 {path}。");
        Console.WriteLine("Reload shadow copies only load files.");
    }
}
