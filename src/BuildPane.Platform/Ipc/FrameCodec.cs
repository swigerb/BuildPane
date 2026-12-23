using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using BuildPane.Core.Ipc;
using BuildPane.Core.Serialization;

namespace BuildPane.Platform.Ipc;

internal static class FrameCodec
{
    internal static async Task<BridgeMessage?> ReadAsync(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maximum) throw new InvalidDataException("Invalid bridge frame length.");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        var utf8 = new UTF8Encoding(false, true);
        string json = utf8.GetString(data);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("A bridge frame must be a typed JSON object.");
        return JsonSerializer.Deserialize(json, WireJsonContext.Default.BridgeMessage)
            ?? throw new InvalidDataException("The bridge frame was empty.");
    }

    internal static async Task WriteAsync(Stream stream, BridgeMessage message, int maximum, CancellationToken cancellationToken)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message, WireJsonContext.Default.BridgeMessage);
        if (data.Length > maximum) throw new InvalidDataException("Bridge frame exceeds the maximum size.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
