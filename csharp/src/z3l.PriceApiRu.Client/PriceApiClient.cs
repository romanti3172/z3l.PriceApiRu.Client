using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace z3l.PriceApiRu.Client;

public sealed class PriceApiClientOptions
{
    /// <summary>https://priceapi.ru by default; https://urltoprice.com for the international site.</summary>
    public string BaseUrl { get; set; } = "https://priceapi.ru";
    /// <summary>Overall time for one call, waiting for pending pages and retries included. Default 5 minutes.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>How many seconds the server holds one request waiting for the page (0..120, default 60).</summary>
    public int Wait { get; set; } = 60;
    /// <summary>Pause before a retry when the API does not say how long to wait. Default 5 seconds.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (d, ct) => Task.Delay(d, ct);
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
}

/// <summary>
/// Client of PriceAPI. Every method waits for pages that are still loading (202 / status pending):
/// it pauses for retry_after seconds and repeats the same request until the answer is ready or
/// the overall timeout runs out. Rate limits (429 rate_limited), 5xx and network failures are retried
/// with a pause too; other errors are thrown at once as <see cref="PriceApiException"/>.
/// </summary>
public sealed class PriceApiClient : IDisposable
{
    /// <summary>The API takes up to 100 URLs in one /v1/prices request; longer lists are sent in parts.</summary>
    public const int MaxBatch = 100;

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    readonly HttpClient http;
    readonly bool ownsHttp;
    readonly string apiKey;
    readonly PriceApiClientOptions options;
    readonly string baseUrl;

    /// <param name="apiKey">The key from https://priceapi.ru/cabinet/keys (pa_...).</param>
    /// <param name="options">Base URL, timeout and waits; defaults are fine.</param>
    /// <param name="httpClient">Your own HttpClient (IHttpClientFactory and so on); its Timeout is not used.</param>
    public PriceApiClient(string apiKey, PriceApiClientOptions? options = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("API key is required", nameof(apiKey));
        this.apiKey = apiKey.Trim();
        this.options = options ?? new PriceApiClientOptions();
        baseUrl = this.options.BaseUrl.TrimEnd('/');
        ownsHttp = httpClient == null;
        http = httpClient ?? new HttpClient();
        if (ownsHttp) http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
    }

    /// <summary>Price, stock and details of a product by its page URL (POST /v1/price).</summary>
    /// <exception cref="PriceApiPageException">422: the page did not load or has no price.</exception>
    /// <exception cref="PriceApiTimeoutException">The page was still loading when the timeout ran out.</exception>
    /// <exception cref="PriceApiException">Any other error: invalid_key, no_subscription, quota_exceeded, invalid_url...</exception>
    public async Task<PriceResult> GetPriceAsync(string url, PriceOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL is required", nameof(url));
        var deadline = Deadline(options?.Timeout);
        var body = await SendAsync(HttpMethod.Post, "/v1/price",
            wait => new { url, max_age = options?.MaxAge, wait, city = options?.City },
            deadline, cancellationToken).ConfigureAwait(false);
        return Parse<PriceResult>(body);
    }

    /// <summary>
    /// Prices of many URLs (POST /v1/prices, by 100). Waits until no URL is pending, repeating the request
    /// only for the pending ones. Every URL comes back once, with status ok or error, in the order given
    /// (the same URL twice is answered once; <see cref="PricesItem.Url"/> is the normalized URL).
    /// </summary>
    /// <exception cref="PriceApiTimeoutException">Some URLs were still loading; the finished ones are in PartialResults.</exception>
    public async Task<IReadOnlyList<PricesItem>> GetPricesAsync(IEnumerable<string> urls, PriceOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = (urls ?? throw new ArgumentNullException(nameof(urls))).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        var deadline = Deadline(options?.Timeout);
        var all = new List<PricesItem>();
        for (var start = 0; start < list.Count; start += MaxBatch)
        {
            var chunk = list.Skip(start).Take(MaxBatch).ToList();
            List<PricesItem>? order = null;
            var pending = chunk;
            while (true)
            {
                var send = pending;
                var json = await SendAsync(HttpMethod.Post, "/v1/prices",
                    wait => new { urls = send, max_age = options?.MaxAge, wait, city = options?.City },
                    deadline, cancellationToken).ConfigureAwait(false);
                var answer = Parse<PricesAnswer>(json);
                if (order == null) order = answer.Results;
                else
                {
                    var byUrl = answer.Results.GroupBy(x => x.Url).ToDictionary(x => x.Key, x => x.First());
                    for (var i = 0; i < order.Count; i++)
                        if (order[i].Status == "pending" && byUrl.TryGetValue(order[i].Url, out var done)) order[i] = done;
                }
                pending = order.Where(x => x.Status == "pending").Select(x => x.Url).Distinct().ToList();
                if (pending.Count == 0) break;
                var pause = answer.RetryAfter is > 0 ? TimeSpan.FromSeconds(answer.RetryAfter.Value) : this.options.RetryDelay;
                if (!await PauseAsync(pause, deadline, cancellationToken).ConfigureAwait(false))
                {
                    all.AddRange(order.Where(x => x.Status != "pending"));
                    throw new PriceApiTimeoutException(
                        $"PriceAPI: {pending.Count} page(s) were still loading when the timeout ran out", all);
                }
            }
            all.AddRange(order);
        }
        return all;
    }

    /// <summary>A page of a store's own search results (POST /v1/search).</summary>
    public async Task<SearchResult> SearchAsync(string site, string query, ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(site)) throw new ArgumentException("Site is required", nameof(site));
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Query is required", nameof(query));
        var body = await SendAsync(HttpMethod.Post, "/v1/search",
            wait => new { site, query, page = options?.Page, city = options?.City, max_age = options?.MaxAge, wait },
            Deadline(options?.Timeout), cancellationToken).ConfigureAwait(false);
        return Parse<SearchResult>(body);
    }

    /// <summary>A page of the products of a store's category by its link (POST /v1/category).</summary>
    public async Task<CategoryResult> GetCategoryAsync(string categoryUrl, ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(categoryUrl)) throw new ArgumentException("URL is required", nameof(categoryUrl));
        var body = await SendAsync(HttpMethod.Post, "/v1/category",
            wait => new { url = categoryUrl, page = options?.Page, city = options?.City, max_age = options?.MaxAge, wait },
            Deadline(options?.Timeout), cancellationToken).ConfigureAwait(false);
        return Parse<CategoryResult>(body);
    }

    /// <summary>Sites of search and categories, city keys (GET /v1/sites). Free.</summary>
    public async Task<SitesInfo> GetSitesAsync(CancellationToken cancellationToken = default) =>
        Parse<SitesInfo>(await SendAsync(HttpMethod.Get, "/v1/sites", null, Deadline(null), cancellationToken).ConfigureAwait(false));

    /// <summary>The plan and the responses left this month (GET /v1/account). Free.</summary>
    public async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default) =>
        Parse<AccountInfo>(await SendAsync(HttpMethod.Get, "/v1/account", null, Deadline(null), cancellationToken).ConfigureAwait(false));

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }

    DateTimeOffset Deadline(TimeSpan? timeout) => options.Now() + (timeout ?? options.Timeout);

    /// <summary>
    /// One API call with all the waiting: 202 → pause retry_after and repeat; 429 rate_limited, 5xx and
    /// network failures → pause and repeat; 200 → the body; anything else → exception.
    /// </summary>
    async Task<string> SendAsync(HttpMethod method, string path, Func<int, object>? makeBody, DateTimeOffset deadline, CancellationToken ct)
    {
        var failures = 0;
        while (true)
        {
            var left = deadline - options.Now();
            if (left <= TimeSpan.Zero) throw new PriceApiTimeoutException("PriceAPI: the timeout ran out");
            var wait = Math.Max(0, Math.Min(Math.Min(options.Wait, 120), (int)left.TotalSeconds));

            using var request = new HttpRequestMessage(method, baseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (makeBody != null)
                request.Content = new StringContent(JsonSerializer.Serialize(makeBody(wait), Json), Encoding.UTF8, "application/json");

            int status;
            string text;
            TimeSpan? retryAfterHeader;
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                attempt.CancelAfter(TimeSpan.FromSeconds(wait + 30));
                try
                {
                    using var response = await http.SendAsync(request, attempt.Token).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    retryAfterHeader = response.Headers.RetryAfter?.Delta;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && (e is HttpRequestException || e is OperationCanceledException))
                {
                    // network failure or a hung connection: retry with a growing pause
                    failures++;
                    if (!await PauseAsync(Backoff(failures), deadline, ct).ConfigureAwait(false))
                        throw new PriceApiTimeoutException("PriceAPI: no answer before the timeout: " + e.Message, null, e);
                    continue;
                }
            }

            if (status == 200) return text;

            var error = ReadError(text);
            var retryAfter = ReadRetryAfter(text) ?? retryAfterHeader;

            if (status == 202)
            {
                // the page is still loading: wait as asked and repeat the same request
                if (!await PauseAsync(retryAfter ?? options.RetryDelay, deadline, ct).ConfigureAwait(false))
                    throw new PriceApiTimeoutException("PriceAPI: the page was still loading when the timeout ran out");
                continue;
            }

            if (status == 429 && error?.Code == "rate_limited" || status >= 500)
            {
                failures++;
                var pause = retryAfter ?? (status == 429 ? TimeSpan.FromSeconds(10) : Backoff(failures));
                if (!await PauseAsync(pause, deadline, ct).ConfigureAwait(false))
                    throw Error(status, error, text, path == "/v1/price");
                continue;
            }

            throw Error(status, error, text, path == "/v1/price");
        }
    }

    TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(30, options.RetryDelay.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 5))));

    /// <summary>Waits unless the pause would go past the deadline; false then.</summary>
    async Task<bool> PauseAsync(TimeSpan pause, DateTimeOffset deadline, CancellationToken ct)
    {
        if (pause < TimeSpan.Zero) pause = TimeSpan.Zero;
        if (options.Now() + pause >= deadline) return false;
        await options.Delay(pause, ct).ConfigureAwait(false);
        return true;
    }

    static PriceApiException Error(int status, ApiErrorInfo? error, string text, bool pricePage)
    {
        var code = error?.Code is { Length: > 0 } c ? c : "http_" + status;
        var message = $"PriceAPI {status} {code}: {error?.Message ?? Short(text)}";
        if (status == 422 && pricePage)
        {
            PriceResult? partial = null;
            try { partial = JsonSerializer.Deserialize<PriceResult>(text, Json); } catch (JsonException) { }
            return new PriceApiPageException(code, message, partial, error?.PageTitle, text);
        }
        return new PriceApiException(status, code, message, text);
    }

    static ApiErrorInfo? ReadError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object
                ? e.Deserialize<ApiErrorInfo>(Json)
                : null;
        }
        catch (JsonException) { return null; }
    }

    static TimeSpan? ReadRetryAfter(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("retry_after", out var r) && r.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromSeconds(r.GetDouble())
                : null;
        }
        catch (JsonException) { return null; }
    }

    static T Parse<T>(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException("empty answer");
        }
        catch (JsonException)
        {
            throw new PriceApiException(200, "invalid_answer", "PriceAPI: the answer is not the expected JSON: " + Short(text), text);
        }
    }

    static string Short(string text) => text.Length > 300 ? text.Substring(0, 300) + "..." : text;

    sealed class PricesAnswer
    {
        [JsonPropertyName("results")] public List<PricesItem> Results { get; set; } = new();
        [JsonPropertyName("pending")] public int Pending { get; set; }
        [JsonPropertyName("retry_after")] public int? RetryAfter { get; set; }
    }
}
