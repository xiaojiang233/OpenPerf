using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using OpenPerf.Core.Ipc;

namespace OpenPerf.Daemon;

internal sealed class IpcServer(MonitorHost monitor)
{
    private const int MaxClients = 8;

    public async Task RunAsync(CancellationToken stop)
    {
        var clients = new List<Task>(MaxClients);
        Socket? listener = OperatingSystem.IsWindows() ? null : BindUnixSocket();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                clients.RemoveAll(static task => task.IsCompletedSuccessfully);
                if (clients.Count == MaxClients)
                {
                    Task finished = await Task.WhenAny(clients).ConfigureAwait(false);
                    await finished.ConfigureAwait(false);
                    clients.Remove(finished);
                }

                Stream stream = listener is null
                    ? await AcceptPipeAsync(stop).ConfigureAwait(false)
                    : new NetworkStream(await listener.AcceptAsync(stop).ConfigureAwait(false), ownsSocket: true);
                clients.Add(HandleClientAsync(stream, stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            listener?.Dispose();
            if (listener is not null)
                File.Delete(IpcEndpoint.UnixSocketPath);
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(Stream stream, CancellationToken stop)
    {
        using (stream)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                IpcResponse response;
                try
                {
                    IpcRequest request = await IpcEndpoint.ReadAsync(
                        stream, OpenPerfJsonContext.Default.IpcRequest, deadline.Token).ConfigureAwait(false);
                    // Stop may await an on-disk commit separately from the request read deadline.
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    response = await monitor.DispatchAsync(request, stop).ConfigureAwait(false);
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    response = monitor.Error("invalid_request");
                }

                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await IpcEndpoint.WriteAsync(stream, response, OpenPerfJsonContext.Default.IpcResponse, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                // A disconnected/cancelled client only owns this connection.
            }
        }
    }

    private static async Task<NamedPipeServerStream> AcceptPipeAsync(CancellationToken stop)
    {
        var pipe = new NamedPipeServerStream(IpcEndpoint.WindowsPipeName, PipeDirection.InOut, MaxClients,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static Socket BindUnixSocket()
    {
        // Program holds the per-user daemon lock before this stale endpoint cleanup.
        File.Delete(IpcEndpoint.UnixSocketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(IpcEndpoint.UnixSocketPath));
            listener.Listen(MaxClients);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }
}
