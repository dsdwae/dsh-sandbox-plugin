using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCPHub.SandboxExecutor.Protocol;

public sealed class PipeRequest
{
    public string RequestId { get; set; } = "";
    public string Action { get; set; } = "";
    public JsonElement Payload { get; set; }
}

public sealed class PipeError
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class PipeResponse
{
    public string RequestId { get; set; } = "";
    public bool Success { get; set; }
    public JsonElement? Result { get; set; }
    public PipeError? Error { get; set; }

    public static PipeResponse Ok(string requestId, object? result = null) => new()
    {
        RequestId = requestId,
        Success = true,
        Result = result == null ? null : JsonSerializer.SerializeToElement(result, PipeProtocol.JsonOptions),
    };

    public static PipeResponse Fail(string requestId, string code, string message) => new()
    {
        RequestId = requestId,
        Success = false,
        Error = new PipeError { Code = code, Message = message },
    };
}

public static class PipeProtocol
{
    public const string PipeName = "MCPHubSandboxExecutor";
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        var read = await ReadExactAsync(stream, header, ct);
        if (read == 0) return null;
        if (read != 4) throw new EndOfStreamException("incomplete frame header");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"invalid frame length: {length}");

        var body = new byte[length];
        var got = await ReadExactAsync(stream, body, ct);
        if (got != length) throw new EndOfStreamException("incomplete frame body");
        return body;
    }

    public static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (body.Length > MaxFrameBytes)
            throw new InvalidDataException("frame too large");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
