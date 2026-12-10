
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TranSnowEmber;

internal static class WorkspaceInstance
{
    public static string Channel { get; } = CreateChannel();

    private static string CreateChannel()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var id = $"cn.transnow.ember:{identity.User?.Value}:{Process.GetCurrentProcess().SessionId}";
        return "TranSnowEmber-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..20];
    }

    public static bool TryAcquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public static async Task<bool> TryActivate()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Channel, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2500).ConfigureAwait(false);
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
                AllowSetForegroundWindow(processId);
            return true;
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async Task Listen(Action activate, CancellationToken token)
    {
        var buffer = new byte[1];
        while (!token.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Channel, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            // A launcher closes the connection after granting foreground permission.
            using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(token);
            disconnect.CancelAfter(TimeSpan.FromSeconds(1));
            try { await pipe.ReadAsync(buffer.AsMemory(), disconnect.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException) { }
            if (!token.IsCancellationRequested) activate();
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
