using System.Buffers;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OpenPerf.Core.Ipc;

public static class IpcEndpoint
{
    public const string WindowsPipeName = "openperf.v1";
    public const string UiControlPipeName = "openperf.ui.control.v1";
    public const string UiSingleInstanceMutexName = @"Local\OpenPerf.UI.SingleInstance.v1";
    public const int MaximumMessageBytes = 64 * 1024;
    private static readonly byte[] Newline = [(byte)'\n'];

    public static string StateDirectory => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenPerf")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openperf");

    public static string ConfigFilePath => Path.Combine(StateDirectory, "config.json");

    public static string UnixSocketPath => Path.Combine(StateDirectory, "v1.sock");
    public static string UiControlUnixSocketPath => Path.Combine(StateDirectory, "ui.control.v1.sock");

    public static async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using Stream stream = await ConnectAsync(timeout.Token).ConfigureAwait(false);
        // Stopping can wait for a recording to finish committing. The caller controls that lifetime.
        timeout.CancelAfter(request.Command == IpcCommands.Stop ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(30));
        await WriteAsync(stream, request, OpenPerfJsonContext.Default.IpcRequest, timeout.Token).ConfigureAwait(false);
        return await ReadAsync(stream, OpenPerfJsonContext.Default.IpcResponse, timeout.Token).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        where T : class
    {
        const int capacity = MaximumMessageBytes + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            int length = 0;
            while (length < capacity)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(length, capacity - length), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                    throw new EndOfStreamException("Expected a newline-terminated IPC message.");

                int newline = Array.IndexOf(buffer, (byte)'\n', length, count);
                if (newline >= 0)
                    return JsonSerializer.Deserialize(buffer.AsSpan(0, newline), type)
                        ?? throw new JsonException("Expected a JSON object.");
                length += count;
            }

            throw new InvalidDataException("IPC message exceeds 64 KiB.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task WriteAsync<T>(
        Stream stream, T message, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, type);
        if (payload.Length > MaximumMessageBytes)
            throw new InvalidDataException("IPC message exceeds 64 KiB.");

        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(Newline, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", WindowsPipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        var endpoint = new UnixDomainSocketEndPoint(UnixSocketPath);
        while (true)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressNotAvailable or
                SocketError.ConnectionRefused)
            {
                socket.Dispose();
                // The daemon may still be creating its socket, or replacing a stale socket after a restart.
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
