using OpenPerf.Core.Ipc;
using Xunit;

namespace OpenPerf.Core.Tests;

public sealed class IpcEndpointTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReadEnforcesMaximumPayloadWithRentedBuffer(int extraBytes)
    {
        var bytes = new byte[IpcEndpoint.MaximumMessageBytes + extraBytes + 1];
        bytes.AsSpan().Fill((byte)' ');
        "{\"command\":\"status\"}"u8.CopyTo(bytes);
        bytes[^1] = (byte)'\n';
        using var stream = new MemoryStream(bytes);

        Task<IpcRequest> read = IpcEndpoint.ReadAsync(stream, OpenPerfJsonContext.Default.IpcRequest, CancellationToken.None);
        if (extraBytes == 0)
            Assert.Equal(IpcCommands.Status, (await read).Command);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => read);
    }
}
