using SocialAgent.Host.Mcp.Events.Webhooks;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace SocialAgent.Host.Telemetry;

public static class TelemetryServiceExtensions
{
    public const string ServiceName = "SocialAgent";

    public static IServiceCollection AddSocialAgentTelemetry(this IServiceCollection services)
    {
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                // Webhook POSTs are left out: their URLs can carry capability tokens.
                .AddHttpClientInstrumentation(options =>
                    options.FilterHttpRequestMessage = request => !WebhookSender.IsWebhookRequest(request))
                .AddSource("Npgsql")
                .AddOtlpExporter())
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddNpgsqlInstrumentation()
                .AddOtlpExporter());

        return services;
    }
}
