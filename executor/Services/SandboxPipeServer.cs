using System.IO.Pipes;
using System.Text.Json;
using MCPHub.SandboxExecutor.Protocol;

namespace MCPHub.SandboxExecutor.Services;

/// <summary>
/// Named-pipe server for the sandbox executor. Frames are a 4-byte little-endian
/// length followed by UTF-8 JSON, matching the existing MCP Hub pipe convention.
/// The protocol server is independent of process creation; SandboxRunner owns the Step 3 execution path.
/// </summary>
public sealed class SandboxPipeServer : IDisposable
{
    private readonly Func<PipeRequest, Task<PipeResponse>> _handler;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    private bool _disposed;

    public SandboxPipeServer(Func<PipeRequest, Task<PipeResponse>> handler, Action<string> log)
    {
        _handler = handler;
        _log = log;
    }

    public void Start()
    {
        if (_acceptTask != null) return;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log($"listening on \\\\.\\pipe\\{PipeProtocol.PipeName}");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    PipeProtocol.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(ct);
                _ = HandleClientAsync(pipe, ct);
                pipe = null; // ownership transferred to the client task
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _log($"accept error: {ex.Message}");
                try { await Task.Delay(250, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    var frame = await PipeProtocol.ReadFrameAsync(pipe, ct);
                    if (frame == null) break;

                    PipeResponse response;
                    PipeRequest? request = null;
                    try
                    {
                        request = JsonSerializer.Deserialize<PipeRequest>(frame, PipeProtocol.JsonOptions);
                        if (request == null || string.IsNullOrWhiteSpace(request.RequestId))
                        {
                            response = PipeResponse.Fail("", "BAD_REQUEST", "RequestId is required");
                        }
                        else
                        {
                            _log($"request {request.RequestId} action={request.Action}");
                            response = await _handler(request);
                        }
                    }
                    catch (JsonException ex)
                    {
                        response = PipeResponse.Fail("", "BAD_JSON", ex.Message);
                    }
                    catch (Exception ex)
                    {
                        response = PipeResponse.Fail(request?.RequestId ?? "", "INTERNAL", ex.Message);
                    }

                    var bytes = JsonSerializer.SerializeToUtf8Bytes(response, PipeProtocol.JsonOptions);
                    await PipeProtocol.WriteFrameAsync(pipe, bytes, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                _log($"client error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _acceptTask?.Wait(2000); } catch { }
        _cts.Dispose();
    }
}
