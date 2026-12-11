using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure;

/// <summary>A refusal of MatDock: its status and what its JSON said (<c>{ "error": … }</c>, English, for the log).</summary>
internal sealed class MatDockApiException(HttpStatusCode status, string? error) : Exception($"MatDock answered {(int)status}: {error}")
{
    public HttpStatusCode Status { get; } = status;

    public string? Error { get; } = error;
}

/// <summary>
/// The device API of MatDock (<c>/api/v1/device/…</c>): the sign-in of this computer in the browser (start, poll), the environments it may connect
/// and its own disconnect. The Docker API of an environment does not go through here but through <see cref="Docker.MatDockTransport"/>.
/// Network failures stay what they are (HttpRequestException, TaskCanceledException); MatDock's refusals become <see cref="MatDockApiException"/>.
/// </summary>
internal sealed class MatDockClient : IDisposable
{
    /// <summary>The name of this app in MatDock's list of connected apps.</summary>
    public const string ClientId = "thixdock";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    private MatDockClient(HttpClient http) => _http = http;

    /// <summary>Tests hand in their own handler (a MatDock in memory).</summary>
    internal static Func<HttpMessageHandler>? HandlerForTests { get; set; }

    /// <param name="address">The address of MatDock (https://dock.example.com, also below a path).</param>
    /// <param name="key">The key of this computer (null: only the sign-in).</param>
    public static MatDockClient Create(string address, string? key)
    {
        var http = new HttpClient(HandlerForTests?.Invoke() ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, disposeHandler: true)
        {
            BaseAddress = new Uri(address.Trim().TrimEnd('/') + "/api/v1/device/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(CloudClient.UserAgent);
        if (!string.IsNullOrEmpty(key))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return new MatDockClient(http);
    }

    /// <summary>Starts the sign-in of this computer: MatDock answers a code that the person confirms in the browser.</summary>
    public async Task<MatDockDeviceStart> StartDeviceSignInAsync(string deviceName, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync("start", new { client = ClientId, deviceName }, Json, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<MatDockDeviceStart>(response, cancellationToken);
    }

    /// <summary>The key of this computer once the person allowed it in the browser; null while it waits (428).</summary>
    public async Task<MatDockDeviceToken?> PollDeviceSignInAsync(string deviceCode, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync("poll", new { deviceCode }, Json, cancellationToken);
        if (response.StatusCode is HttpStatusCode.PreconditionRequired or HttpStatusCode.TooManyRequests)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var token = await ReadAsync<MatDockDeviceToken>(response, cancellationToken);
        return string.IsNullOrEmpty(token.Token) ? throw new JsonException("MatDock sent no key.") : token;
    }

    /// <summary>The environments this computer may connect, with the account it is signed in with.</summary>
    public async Task<MatDockEnvironments> GetEnvironmentsAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync("environments", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var answer = await ReadAsync<MatDockEnvironments>(response, cancellationToken);
        return answer with { Environments = answer.Environments ?? [] };
    }

    /// <summary>Disconnects this computer: its key stops working in MatDock.</summary>
    public async Task RevokeAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.DeleteAsync("key", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public void Dispose() => _http.Dispose();

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? error = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.String)
            {
                error = value.GetString();
            }
        }
        catch (JsonException)
        {
            // an answer that is no JSON of MatDock (a proxy's page): the status says enough
        }

        throw new MatDockApiException(response.StatusCode, error);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("MatDock sent an empty answer.");
}
