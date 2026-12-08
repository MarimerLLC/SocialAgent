using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace SocialAgent.Host.Mcp.Events.Webhooks;

/// <summary>The outcome of one POST to a callback URL.</summary>
/// <param name="Category">On failure, the SEP-3415 category: never anything from the endpoint's response.</param>
/// <param name="Permanent">410 or 413: retrying won't help.</param>
/// <param name="Rejected">
/// The endpoint answered and refused: a 4xx other than 408 and 429 (which mean "later", like a 5xx).
/// </param>
internal sealed record WebhookAttempt(bool Success, string? Category, bool Permanent, string? Body = null, bool Rejected = false);

/// <summary>Signs and POSTs webhook bodies: event deliveries and verification challenges.</summary>
internal sealed class WebhookSender(IHttpClientFactory httpClients, IOptions<EventsOptions> options, TimeProvider time,
    ILogger<WebhookSender> logger)
{
    public const string HttpClientName = "socialagent-webhooks";

    /// <summary>
    /// Marks webhook requests so tracing leaves them out: a callback URL can carry a capability
    /// token in its path, and a span's <c>url.full</c> would record it.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> UntracedKey = new("SocialAgent.Webhook");

    /// <summary>The HttpClient for verification challenges: no pooled connections, so each one dials the pinned addresses.</summary>
    public const string VerificationClientName = "socialagent-webhook-verification";

    /// <summary>
    /// The addresses a request may connect to, already resolved, checked and rate limited, so a
    /// second DNS answer can't send it somewhere else.
    /// </summary>
    public static readonly HttpRequestOptionsKey<IPAddress[]> PinnedAddressesKey = new("SocialAgent.Webhook.PinnedAddresses");

    public static bool IsWebhookRequest(HttpRequestMessage request) =>
        request.Options.TryGetValue(UntracedKey, out var marked) && marked;

    private const int MaxResponseBytes = 4096;

    private readonly WebhookOptions _options = options.Value.Webhooks;

    /// <summary>
    /// One POST. <paramref name="keys"/> holds the current secret's key and, during rotation, the
    /// previous one; each gets its own signature.
    /// </summary>
    public async Task<WebhookAttempt> PostAsync(Uri url, string subscriptionId, string webhookId, byte[] body,
        IReadOnlyList<byte[]> keys, CancellationToken ct, bool readBody = false, IPAddress[]? pinned = null)
    {
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Options.Set(UntracedKey, true);
        if (pinned is not null)
        {
            request.Options.Set(PinnedAddressesKey, pinned);
        }
        request.Headers.TryAddWithoutValidation("webhook-id", webhookId);
        request.Headers.TryAddWithoutValidation("webhook-timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("webhook-signature",
            string.Join(' ', keys.Select(k => WebhookSignature.Sign(k, webhookId, timestamp, body))));
        request.Headers.TryAddWithoutValidation("X-MCP-Subscription-Id", subscriptionId);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            var client = httpClients.CreateClient(pinned is null ? HttpClientName : VerificationClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                return new WebhookAttempt(true, null, false, readBody ? await ReadLimitedAsync(response, timeout.Token) : null);
            }
            var permanent = response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.RequestEntityTooLarge;
            if (status is >= 300 and < 400)
            {
                // The spec's categories have no "redirect"; the client sees http_4xx, the operator this.
                logger.LogWarning("Webhook endpoint {Host} answered {Status} (a redirect, not followed); reported as http_4xx",
                    url.Host, status);
            }
            var rejected = status < 500 && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
            return new WebhookAttempt(false, status >= 500 ? "http_5xx" : "http_4xx", permanent, Rejected: rejected);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebhookAttempt(false, "timeout", false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return new WebhookAttempt(false, "tls_error", false);
        }
        catch (HttpRequestException)
        {
            // Refused, unreachable, unresolvable, or an address webhooks may not reach.
            return new WebhookAttempt(false, "connection_refused", false);
        }
    }

    /// <summary>
    /// Sends the verification challenge, signed with <paramref name="key"/>. Null if the endpoint
    /// echoed it back; otherwise the failure category.
    /// </summary>
    /// <param name="addresses">The addresses the challenge was rate limited against; it connects only to these.</param>
    public async Task<string?> VerifyAsync(Uri url, string subscriptionId, byte[] key, IPAddress[] addresses, CancellationToken ct)
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "verification", ["challenge"] = challenge }.ToJsonString());
        var attempt = await PostAsync(url, subscriptionId, WebhookSignature.NewMessageId("verification"), body, [key], ct,
            readBody: true, pinned: addresses);
        if (!attempt.Success)
        {
            return attempt.Category;
        }

        string? echoed = null;
        try
        {
            echoed = JsonNode.Parse(attempt.Body ?? "")?["challenge"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
        }
        return echoed is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(echoed), Encoding.UTF8.GetBytes(challenge))
            ? null
            : "challenge_failed";
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }
}
