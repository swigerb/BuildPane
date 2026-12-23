using System.Buffers.Binary;
using System.Text;
using BuildPane.Core.Ipc;
using BuildPane.Platform.Ipc;

namespace BuildPane.Tests.Platform;

public sealed class FrameCodecTests
{
    [Fact]
    public async Task Frames_round_trip_and_reject_oversized_before_reading_payload()
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, new HelloMessage(1, "1.0"), 100, TestContext.Current.CancellationToken);
        stream.Position = 0;
        var frame = Assert.IsType<HelloMessage>(await FrameCodec.ReadAsync(stream, 100, CancellationToken.None));
        Assert.Equal("1.0", frame.AppVersion);
        stream.SetLength(0);
        stream.Position = 0;
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 101);
        stream.Write(header);
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(stream, 100, CancellationToken.None));
        Assert.Equal(4, stream.Position);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"notType\":1}")]
    [InlineData("{\"type\":\"unknown\"}")]
    [InlineData("{broken")]
    public async Task Rejects_malformed_frames(string data)
    {
        using var stream = new MemoryStream();
        byte[] bytes = Encoding.UTF8.GetBytes(data);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        stream.Write(header);
        stream.Write(bytes);
        stream.Position = 0;
        await Assert.ThrowsAnyAsync<Exception>(() => FrameCodec.ReadAsync(stream, 100, CancellationToken.None));
    }
}
