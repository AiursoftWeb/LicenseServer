using System.Net.Http.Headers;
using Aiursoft.LicenseServer.Configuration;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record PaddleCustomerProfile(string? Email, string? Locale);

public interface IPaddleApiClient
{
    Task<PaddleCustomerProfile?> GetCustomerAsync(PaddleSettings settings, string customerId, CancellationToken cancellationToken = default);

    Task<string?> GetCustomerEmailAsync(PaddleSettings settings, string customerId, CancellationToken cancellationToken = default);

    Task<JObject?> GetTransactionAsync(PaddleSettings settings, string transactionId, CancellationToken cancellationToken = default);
}

public sealed class PaddleApiClient(
    IHttpClientFactory httpClientFactory,
    ILogger<PaddleApiClient> logger) : IPaddleApiClient
{
    public async Task<PaddleCustomerProfile?> GetCustomerAsync(
        PaddleSettings settings,
        string customerId,
        CancellationToken cancellationToken = default)
    {
        if (!settings.IsApiConfigured || string.IsNullOrWhiteSpace(customerId))
        {
            return null;
        }

        try
        {
            var client = httpClientFactory.CreateClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var url = $"{settings.ApiBaseUrl}/customers/{Uri.EscapeDataString(customerId.Trim())}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Paddle customer lookup returned HTTP {StatusCode} for customer {CustomerId} in {Environment}.",
                    (int)response.StatusCode,
                    customerId,
                    settings.EnvironmentName);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var json = JObject.Parse(content);
            var data = json["data"] as JObject;
            var email = data?["email"] is JValue { Type: not JTokenType.Null } emailToken ? emailToken.Value<string>()?.Trim() : null;
            var locale = data?["locale"] is JValue { Type: not JTokenType.Null } localeToken ? localeToken.Value<string>()?.Trim() : null;
            var normalizedEmail = string.IsNullOrWhiteSpace(email) ? null : email;
            var normalizedLocale = string.IsNullOrWhiteSpace(locale) ? null : locale;
            return normalizedEmail == null && normalizedLocale == null
                ? null
                : new PaddleCustomerProfile(normalizedEmail, normalizedLocale);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to query Paddle customer {CustomerId} in {Environment}.", customerId, settings.EnvironmentName);
            return null;
        }
    }

    public async Task<string?> GetCustomerEmailAsync(
        PaddleSettings settings,
        string customerId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetCustomerAsync(settings, customerId, cancellationToken);
        return profile?.Email;
    }

    public async Task<JObject?> GetTransactionAsync(
        PaddleSettings settings,
        string transactionId,
        CancellationToken cancellationToken = default)
    {
        if (!settings.IsApiConfigured || string.IsNullOrWhiteSpace(transactionId))
        {
            return null;
        }

        try
        {
            var client = httpClientFactory.CreateClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var url = $"{settings.ApiBaseUrl}/transactions/{Uri.EscapeDataString(transactionId.Trim())}?include=customer";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Paddle transaction lookup returned HTTP {StatusCode} for transaction {TransactionId} in {Environment}.",
                    (int)response.StatusCode,
                    transactionId,
                    settings.EnvironmentName);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var json = JObject.Parse(content);
            return json["data"] as JObject;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to query Paddle transaction {TransactionId} in {Environment}.", transactionId, settings.EnvironmentName);
            return null;
        }
    }
}
