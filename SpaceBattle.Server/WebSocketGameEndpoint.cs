using System.Buffers;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed class WebSocketGameEndpoint : IGameEndpoint
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IGameCodec _codec;
    private readonly int _minimumStateBytes;
    private readonly LoopbackListener _listener;

    public IGameExchange Exchange { get; }
    public Uri Address => new UriBuilder(_listener.Address) { Scheme = "ws" }.Uri;

    public WebSocketGameEndpoint(IGameExchange exchange) : this(exchange, 0) { }

    public WebSocketGameEndpoint(IGameExchange exchange, int minimumStateBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumStateBytes);
        _minimumStateBytes = minimumStateBytes;
        Exchange = exchange;
        _codec = Ioc.Resolve<IGameCodec>("Endpoint.Codec");
        _listener = new LoopbackListener();
        _listener.App.UseWebSockets();
        _listener.App.Run(AcceptAsync);
    }

    public Task StartAsync() => _listener.StartAsync();
    public ValueTask DisposeAsync() => _listener.DisposeAsync();

    private IGameSubscription? Subscribe(HttpRequest request, PlayerSession session)
    {
        if (request.Path == "/" && request.Query.Count == 0) return null;
        const string prefix = "/games/";
        var path = request.Path.Value!;
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.Length != prefix.Length + 36 ||
            !Guid.TryParseExact(path.AsSpan(prefix.Length), "D", out var id) || id == Guid.Empty)
            throw new FormatException();
        long? lastSeen = null;
        if (request.Query.TryGetValue("lastSeen", out var value))
        {
            if (!long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var step))
                throw new FormatException();
            lastSeen = step;
        }
        if (request.Query.Count != (lastSeen.HasValue ? 2 : 1)) throw new FormatException();
        var role = request.Query["role"].ToString() switch
        {
            "observer" => GameRole.Observer,
            "agent" => GameRole.Agent,
            _ => throw new FormatException()
        };
        return Exchange.Subscribe(session, id, role, lastSeen);
    }

    private async Task AcceptAsync(HttpContext request)
    {
        if (!request.WebSockets.IsWebSocketRequest)
        {
            request.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        PlayerSession session;
        try { session = BearerSession.Read(request.Request, Exchange); }
        catch (UnauthorizedAccessException)
        {
            request.Response.StatusCode = StatusCodes.Status401Unauthorized;
            request.Response.Headers.WWWAuthenticate = "Bearer";
            await request.Response.WriteAsJsonAsync(new { code = "unauthorized" });
            return;
        }

        IGameSubscription? subscription;
        try { subscription = Subscribe(request.Request, session); }
        catch (GameBusyException) { request.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
        catch (FormatException) { request.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        catch (KeyNotFoundException) { request.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        catch (UnauthorizedAccessException) { request.Response.StatusCode = StatusCodes.Status404NotFound; return; }

        using var connection = subscription;
        using var socket = await request.WebSockets.AcceptWebSocketAsync();
        using var stop = _listener.App.Lifetime.ApplicationStopping.Register(socket.Abort);
        try
        {
            var status = await ExchangeAsync(socket, connection);
            await socket.CloseOutputAsync(status, null, CancellationToken.None);
        }
        catch (WebSocketException) { } // The peer disconnected.
        catch (OperationCanceledException) { } // The host aborted the pending read.
    }

    private async Task<WebSocketCloseStatus> ExchangeAsync(WebSocket socket, IGameSubscription? connection)
    {
        if (connection is null)
        {
            var frame = await socket.ReceiveAsync(new Memory<byte>(new byte[1]), CancellationToken.None);
            return frame.MessageType == WebSocketMessageType.Close
                ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation;
        }

        using var abort = connection.Disconnected.Register(socket.Abort);
        var send = SendAsync(socket, connection);
        var receive = ReceiveAsync(socket, connection);
        // Stop publishing on a failed write even if the peer has not closed its input yet.
        await Task.WhenAny(receive, send);
        connection.Dispose();
        await send;
        return await receive;
    }

    private async Task SendAsync(WebSocket socket, IGameSubscription connection)
    {
        await foreach (var message in connection.Messages.ReadAllAsync())
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
            // Optional wire-size floor for loopback measurements. JSON permits trailing whitespace.
            if (message.Type == GameMessageType.State && bytes.Length < _minimumStateBytes)
            {
                var length = bytes.Length;
                Array.Resize(ref bytes, _minimumStateBytes);
                bytes.AsSpan(length).Fill((byte)' ');
            }
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, connection.Disconnected);
        }
    }

    private async Task<WebSocketCloseStatus> ReceiveAsync(WebSocket socket, IGameSubscription connection)
    {
        var buffer = new byte[JsonGameCodec.DefaultMaxBytes + 1];
        var size = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(size), connection.Disconnected);
            if (frame.MessageType == WebSocketMessageType.Close) return WebSocketCloseStatus.NormalClosure;
            if (frame.MessageType != WebSocketMessageType.Text) return WebSocketCloseStatus.InvalidMessageType;
            size += frame.Count;
            if (size == buffer.Length) return WebSocketCloseStatus.MessageTooBig;
            if (!frame.EndOfMessage) continue;
            try { connection.Submit(_codec.Decode(new ReadOnlySequence<byte>(buffer, 0, size))); }
            catch (FormatException) { connection.InvalidMessage(); }
            size = 0;
        }
    }
}
