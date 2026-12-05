using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WebhookInbox.Api;

namespace WebhookInbox.Tests;

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inbox-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}

internal static class Events
{
    public static string StripePaymentIntent(string eventId, string type, string pi, long amount = 4200) =>
        new JsonObject
        {
            ["id"] = eventId,
            ["object"] = "event",
            ["type"] = type,
            ["data"] = new JsonObject
            {
                ["object"] = new JsonObject { ["id"] = pi, ["object"] = "payment_intent", ["amount"] = amount, ["currency"] = "usd" },
            },
        }.ToJsonString();

    public static string StripeRefund(string eventId, string pi, long amount, long refunded) =>
        new JsonObject
        {
            ["id"] = eventId,
            ["object"] = "event",
            ["type"] = "charge.refunded",
            ["data"] = new JsonObject
            {
                ["object"] = new JsonObject { ["id"] = "ch_1", ["payment_intent"] = pi, ["amount"] = amount, ["amount_refunded"] = refunded, ["currency"] = "usd" },
            },
        }.ToJsonString();

    public static string RazorpayPayment(string type, string id, long amount = 50000) =>
        new JsonObject
        {
            ["entity"] = "event",
            ["event"] = type,
            ["payload"] = new JsonObject
            {
                ["payment"] = new JsonObject
                {
                    ["entity"] = new JsonObject { ["id"] = id, ["amount"] = amount, ["currency"] = "INR" },
                },
            },
        }.ToJsonString();
}

/// <summary>Runs the real service on a free local port with its inbox in a temp folder.</summary>
internal sealed class InboxHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TempDir _dir;

    private InboxHost(WebApplication app, TempDir dir, HttpClient client)
    {
        _app = app;
        _dir = dir;
        Client = client;
    }

    public HttpClient Client { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<InboxHost> StartAsync()
    {
        var dir = new TempDir();
        var app = InboxApp.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Inbox:Path"] = dir.Path,
                ["Processing:PollIntervalSeconds"] = "0.1",
                ["Processing:BaseRetryDelaySeconds"] = "60",
            });
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new InboxHost(app, dir, new HttpClient { BaseAddress = new Uri(address) });
    }

    /// <summary>Polls until the condition holds or five seconds pass.</summary>
    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(50);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _dir.Dispose();
    }
}
