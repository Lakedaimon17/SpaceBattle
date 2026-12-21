using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SpaceBattle.Observer;

internal static class BrowserView
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task RunAsync(ObserverFeed feed, long? seen, CancellationToken stop)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var path = $"/{Guid.NewGuid():N}/";
        app.UseWebSockets();
        app.Run(async context =>
        {
            var request = context.Request;
            var origin = app.Urls.Single();
            if (request.Host.Value != new Uri(origin).Authority || !HttpMethods.IsGet(request.Method))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (request.Path == path)
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers.ContentSecurityPolicy =
                    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
                    "connect-src " + origin.Replace("http://", "ws://") + "; frame-ancestors 'none'";
                await using var page = typeof(BrowserView).Assembly
                    .GetManifestResourceStream("SpaceBattle.Observer.index.html")!;
                await page.CopyToAsync(context.Response.Body, context.RequestAborted);
                return;
            }
            if (request.Path != path + "stream" || !context.WebSockets.IsWebSocketRequest ||
                request.Headers.Origin.ToString() != origin)
            {
                context.Response.StatusCode = 403;
                return;
            }
            var lastSeen = seen;
            if (request.Query.Count != 0)
            {
                if (request.Query.Count != 1 || !long.TryParse(request.Query["lastSeen"].ToString(),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var tick))
                {
                    context.Response.StatusCode = 400;
                    return;
                }
                lastSeen = tick;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, app.Lifetime.ApplicationStopping, stop);
            try { await StreamAsync(socket, feed, lastSeen, lifetime); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (WebSocketException) { socket.Abort(); }
        });
        await app.StartAsync(stop);
        Console.WriteLine(app.Urls.Single() + path);
        await app.WaitForShutdownAsync(stop);
    }

    private static async Task StreamAsync(WebSocket browser, ObserverFeed feed, long? seen,
        CancellationTokenSource lifetime)
    {
        // Any input (including a close) releases the upstream subscription, even between ticks.
        var input = browser.ReceiveAsync(new Memory<byte>(new byte[1]), lifetime.Token).AsTask();
        var output = PublishAsync();
        try { await await Task.WhenAny(input, output); }
        finally
        {
            await lifetime.CancelAsync();
            try { await Task.WhenAll(input, output); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        async Task PublishAsync()
        {
            await foreach (var frame in feed.ReadAsync(seen, lifetime.Token))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, Json);
                await browser.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
                if (frame.Outcome.IsFinished)
                    await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, lifetime.Token);
            }
        }
    }
}
