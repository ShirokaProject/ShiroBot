using System.Runtime.InteropServices;
using ShiroBot.Hosting.Runtime;

namespace ShiroBot.Hosting;

internal enum ShutdownReason
{
    ConsoleExit,
    StopRequested
}

/// <summary>Console, OS and power requests all end the same wait, even during startup.</summary>
internal sealed class HostLifetime
{
    private readonly TaskCompletionSource<ShutdownReason> _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HostLifetime(bool supervised = false)
    {
        PowerControl = new HostPowerControl(RequestShutdown, supervised);
    }

    public HostPowerControl PowerControl { get; }
    public Task<ShutdownReason> ShutdownRequested => _shutdown.Task;

    public void ExitConsole() => _shutdown.TrySetResult(ShutdownReason.ConsoleExit);

    private void RequestShutdown() => _shutdown.TrySetResult(ShutdownReason.StopRequested);

    public IDisposable ListenForShutdown() => new SignalRegistration(RequestShutdown);

    public void CompleteRestart()
    {
        if (PowerControl.ExitCode != 0) Environment.ExitCode = PowerControl.ExitCode;
        PowerControl.CompleteRestart();
    }

    private sealed class SignalRegistration : IDisposable
    {
        private readonly Action _requestShutdown;
        private readonly PosixSignalRegistration? _interrupt;
        private readonly PosixSignalRegistration? _terminate;

        public SignalRegistration(Action requestShutdown)
        {
            _requestShutdown = requestShutdown;
            Console.CancelKeyPress += OnConsoleCancel;
            if (OperatingSystem.IsWindows()) return;

            try
            {
                _interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
                _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void OnConsoleCancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            _requestShutdown();
        }

        private void OnSignal(PosixSignalContext context)
        {
            context.Cancel = true;
            _requestShutdown();
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= OnConsoleCancel;
            _interrupt?.Dispose();
            _terminate?.Dispose();
        }
    }
}
