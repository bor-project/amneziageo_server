using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XuiApi
{
    internal const string ClientName = "3x-ui";
    private readonly IHttpClientFactory _factory;
    private readonly Uri _address;
    private readonly string _token;

    /// <summary>
    /// ctor
    /// </summary>
    public XuiApi(IHttpClientFactory factory, Uri address, string token)
    {
        _factory = factory;
        _address = address;
        _token = token;
    }

    internal string Address => _address.AbsoluteUri;

    public Task<JsonElement> GetAsync(string route, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, route, null, ct);

    public Task<JsonElement> PostAsync(string route, object payload, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, route, payload, ct);

    internal async Task<JsonElement> PostFormAsync(
        string route,
        IReadOnlyDictionary<string, string> fields,
        CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(fields);
        return await SendAsync(HttpMethod.Post, route, content, ct).ConfigureAwait(false);
    }

    public async Task<bool> IsAllowedAsync(string route, CancellationToken ct)
    {
        try
        {
            await GetAsync(route, ct).ConfigureAwait(false);
            return true;
        }
        catch (XrayFailure ex) when (ex.Code is "xray-forbidden" or "xray-route")
        {
            return false;
        }
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string route, object? payload, CancellationToken ct)
    {
        var url = new Uri(_address, "panel/api/" + route);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var accept = new MediaTypeWithQualityHeaderValue("application/json");
        request.Headers.Accept.Add(accept);
        if (payload is not null)
        {
            request.Content = payload as HttpContent ?? JsonContent.Create(payload);
        }

        try
        {
            using var http = _factory.CreateClient(ClientName);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new XrayFailure("xray-unauthorized");
                case HttpStatusCode.Forbidden:
                    throw new XrayFailure("xray-forbidden");
                case HttpStatusCode.NotFound:
                case HttpStatusCode.MethodNotAllowed:
                    throw new XrayFailure("xray-route");
            }

            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                throw new XrayFailure("xray-redirect");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new XrayFailure("xray-unavailable");
            }

            using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success)
                || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new XrayFailure("xray-response");
            }

            if (!success.GetBoolean())
            {
                throw new XrayFailure("xray-rejected");
            }

            return root.TryGetProperty("obj", out var value) ? value.Clone() : default;
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new XrayFailure("xray-tls");
        }
        catch (HttpRequestException)
        {
            throw new XrayFailure("xray-unavailable");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new XrayFailure("xray-timeout");
        }
        catch (JsonException)
        {
            throw new XrayFailure("xray-response");
        }
    }
}
