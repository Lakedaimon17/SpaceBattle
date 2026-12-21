using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace SpaceBattle.Server;

internal sealed class LoopbackListener : IAsyncDisposable
{
    internal WebApplication App { get; }
    private Uri? _address;
    internal Uri Address => _address ?? throw new InvalidOperationException("The listener has not started.");

    internal LoopbackListener()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        App = builder.Build();
    }

    internal async Task StartAsync()
    {
        await App.StartAsync();
        _address = new Uri(App.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        try { await App.StopAsync(); }
        finally { await App.DisposeAsync(); }
    }
}
