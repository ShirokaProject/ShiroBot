using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ShiroBot.Terminal;

namespace ShiroBot.Verification;

internal static partial class ConsoleOutputVerification
{
    private static readonly string LongLine = "中文😀 Podman redirected log " + new string('x', 300);

    public static void Probe()
    {
        if (!Console.IsOutputRedirected) throw new Exception("Probe requires redirected stdout.");
        // Reproduce a Windows runner's legacy console encoding on every test platform.
        Console.OutputEncoding = Encoding.ASCII;
        ConsoleOutput.Info(LongLine);
        ConsoleOutput.Warning("multiline first\n多行 second");
        ConsoleOutput.IsEnabled = false;
        ConsoleOutput.Error("disabled output must not appear");
        ConsoleOutput.IsEnabled = true;
        ConsoleOutput.Notice("notice", "summary", "details");
        var rows = (ICollection)typeof(ConsoleOutput)
            .GetField("ScreenRows", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        if (rows.Count != 0) throw new Exception("Redirected logs retained terminal screen rows.");
        VerifyCompletionProviderLockOrdering();
    }

    private static void VerifyCompletionProviderLockOrdering()
    {
        var outputLock = (Lock)typeof(ConsoleOutput)
            .GetField("OutputLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var originalOut = Console.Out;
        try
        {
            using var redirected = new StringWriter();
            Console.SetOut(redirected);
            var invoked = false;
            var result = ConsoleOutput.ReadPrompt("> ", () =>
            {
                invoked = true;
                if (outputLock.IsHeldByCurrentThread)
                    throw new Exception("Completion provider was invoked while ConsoleOutput.OutputLock was held.");

                // Simulate another thread holding a subsystem lock (e.g. PluginLifecycleLock) and logging via ConsoleOutput.
                var logTask = Task.Run(() => ConsoleOutput.Warning("concurrent log during completion refresh"));
                if (!logTask.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("Deadlock detected: ConsoleOutput.Warning blocked while completion provider ran.");

                return [new ConsoleOutput.ConsoleCommandOption("plugin list", "显示已加载插件")];
            });

            if (!redirected.ToString().EndsWith(Environment.NewLine + "> ", StringComparison.Ordinal))
                throw new Exception("Redirected prompt must appear once without cursor formatting.");
            if (!invoked || result != "done")
                throw new Exception($"Unexpected ReadPrompt verification result: invoked={invoked}, result={result}");
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    public static async Task RunAsync()
    {
        var executable = Environment.ProcessPath ?? throw new Exception("Missing process path.");
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--console-output-probe");
        // A bogus terminal width must have no effect on output consumed by container log drivers.
        start.Environment["COLUMNS"] = "20";
        using var process = Process.Start(start)!;
        await process.StandardInput.WriteLineAsync("done");
        process.StandardInput.Close();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new Exception($"Redirected console probe failed: {error}");
        var normalized = CompiledPattern1().Replace(output.Replace("\r\n", "\n"), "");
        var expected = LongLine + "\nmultiline first\n多行 second\nnotice\nsummary\ndetails\n";
        if (normalized != expected || error.Length != 0)
            throw new Exception($"Redirected output was wrapped, padded, escaped or changed: {output}");
        Console.WriteLine(
            "PASS redirected console: complete UTF-8 lines, original multiline text, no padding/ANSI/screen history, disabled output respected, and completion provider runs outside OutputLock.");
    }

    [GeneratedRegex(@"\[\d{2}:\d{2}:\d{2}\] ", RegexOptions.None)]
    private static partial Regex CompiledPattern1();
}
