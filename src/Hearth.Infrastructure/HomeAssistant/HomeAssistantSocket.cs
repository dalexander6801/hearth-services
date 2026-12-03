using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>One WebSocket connection to Home Assistant, as JSON messages. Tests stand in a scripted Home Assistant.</summary>
internal interface IHomeAssistantSocket : IAsyncDisposable
{
    Task SendAsync(JsonObject message, CancellationToken cancellationToken);

    /// <summary>The next message, or null once Home Assistant has closed the connection.</summary>
    Task<JsonElement?> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>The real connection: a <see cref="ClientWebSocket"/> that pings, so a vanished Home Assistant is noticed within a minute.</summary>
internal sealed class HomeAssistantWebSocket : IHomeAssistantSocket
{
    /// <summary>The whole state of a large home is a few megabytes; anything far beyond that is not Home Assistant.</summary>
    private const int MaxMessageBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sending = new(1, 1);

    private HomeAssistantWebSocket(ClientWebSocket socket) => _socket = socket;

    public static async Task<IHomeAssistantSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(uri, timeout.Token);
            return new HomeAssistantWebSocket(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        await _sending.WaitAsync(cancellationToken);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _sending.Release();
        }
    }

    public async Task<JsonElement?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer.GetMemory(16 * 1024), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            buffer.Advance(result.Count);
            if (buffer.WrittenCount > MaxMessageBytes)
            {
                throw new InvalidDataException("Home Assistant sent a message too large to be one of its answers.");
            }

            if (result.EndOfMessage)
            {
                using var document = JsonDocument.Parse(buffer.WrittenMemory);
                return document.RootElement.Clone();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // Open: Hearth is leaving. CloseReceived: Home Assistant is (restarting); answering completes the handshake.
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // Closing politely is a courtesy; the connection is going either way.
        }
        finally
        {
            _socket.Dispose();
            _sending.Dispose();
        }
    }
}
