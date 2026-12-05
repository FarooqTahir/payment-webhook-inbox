using System.Text.Json.Serialization;
using WebhookInbox.Api.Endpoints;
using WebhookInbox.Api.Inbox;
using WebhookInbox.Api.Processing;
using WebhookInbox.Api.Providers;

namespace WebhookInbox.Api;

public sealed record WebhookSecrets(string Stripe, string Razorpay);

public static class InboxApp
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var config = builder.Configuration;

        var inboxPath = config["Inbox:Path"] ?? Path.Combine(AppContext.BaseDirectory, "data", "inbox");
        var processing = config.GetSection("Processing").Get<ProcessingOptions>() ?? new ProcessingOptions();

        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(processing);
        builder.Services.AddSingleton(new WebhookSecrets(
            config["Webhooks:Stripe:Secret"] ?? "whsec_sandbox_secret",
            config["Webhooks:Razorpay:Secret"] ?? "razorpay_sandbox_secret"));
        builder.Services.AddSingleton<IInboxStore>(new FileInboxStore(inboxPath));
        builder.Services.AddSingleton<PaymentLedger>();
        builder.Services.AddHttpClient();

        var stripeKey = config["Providers:Stripe:ApiKey"];
        if (string.IsNullOrWhiteSpace(stripeKey))
        {
            builder.Services.AddSingleton<IPaymentProvider>(new SimulatedProvider("stripe"));
        }
        else
        {
            builder.Services.AddSingleton<IPaymentProvider>(sp =>
            {
                var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("stripe");
                http.BaseAddress = new Uri("https://api.stripe.com/");
                return new StripeApiProvider(http, stripeKey);
            });
        }

        builder.Services.AddSingleton<IPaymentProvider>(new SimulatedProvider("razorpay"));
        builder.Services.AddSingleton<ProviderRegistry>();
        builder.Services.AddSingleton<InboxProcessor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<InboxProcessor>());
        builder.Services.AddHostedService<SweepService>();

        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapWebhookEndpoints();
        app.MapAdminEndpoints();
        if (config.GetValue("Simulator:Enabled", true))
        {
            app.MapSimulatorEndpoints();
        }

        return app;
    }
}
