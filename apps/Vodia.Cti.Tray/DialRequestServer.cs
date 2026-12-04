using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Tray;

/// <summary>
/// Lets a tel: link (VodiaCtiTray.exe --tel, a separate process) hand its confirmed number to the
/// running tray app of the same user and session, so every dial path (F8, dial window, call back,
/// tel:) shares the same device handling – e.g. the hidden web phone that is closed after the call.
/// The pipe accepts only the current user (PipeOptions.CurrentUserOnly) and only a phone number.
/// </summary>
internal sealed class DialRequestServer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SynchronizationContext _ui;
    private readonly Action<string> _dial;

    public static string PipeName => $"VodiaCtiTray.Dial.{Process.GetCurrentProcess().SessionId}";

    public DialRequestServer(Action<string> dial)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _dial = dial;
        _ = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 256, leaveOpen: true);
                var line = await reader.ReadLineAsync(_cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), _cts.Token);
                var ok = line is { Length: < 64 } && PhoneNumber.TryNormalize(line, out var number, out _);
                if (ok) _ui.Post(_ => _dial(line!), null);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(ok ? "OK\n" : "INVALID\n"), _cts.Token);
                await pipe.FlushAsync(_cts.Token);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
            {
                await Task.Delay(200);
            }
        }
    }

    /// <summary>Client side (tel: process): true if the running tray app took over the call.</summary>
    public static bool TryForward(string number)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(800);
            pipe.Write(Encoding.UTF8.GetBytes(number + "\n"));
            pipe.Flush();
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            return reader.ReadLine() == "OK";
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
