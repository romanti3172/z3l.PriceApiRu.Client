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

/// <summary>Настройки клиента; значения по умолчанию подходят для большинства случаев.</summary>
public sealed class PriceApiClientOptions
{
    /// <summary>Адрес API: по умолчанию https://priceapi.ru, для международного сайта — https://urltoprice.com.</summary>
    public string BaseUrl { get; set; } = "https://priceapi.ru";
    /// <summary>Сколько всего длится один вызов, с ожиданием загрузки страниц и повторами. По умолчанию 5 минут.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Сколько секунд сервер держит один запрос, ожидая загрузки страницы (0..120, по умолчанию 60).</summary>
    public int Wait { get; set; } = 60;
    /// <summary>Пауза перед повтором, если API не сказал, сколько ждать. По умолчанию 5 секунд.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Пауза; подменяется в тестах.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (d, ct) => Task.Delay(d, ct);
    /// <summary>Текущее время; подменяется в тестах.</summary>
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
}

/// <summary>
/// Клиент PriceAPI. Каждый метод сам дожидается загрузки страницы: если API ответил 202 (status pending),
/// клиент ждёт retry_after секунд и повторяет тот же запрос, пока не придёт готовый ответ или не истечёт
/// общий таймаут. Превышение лимита в минуту (429 rate_limited), ответы 5xx и сетевые сбои тоже
/// повторяются с паузой; остальные ошибки сразу бросаются как <see cref="PriceApiException"/>.
/// </summary>
public sealed class PriceApiClient : IDisposable
{
    /// <summary>Сколько ссылок API принимает в одном запросе /v1/prices; длинные списки отправляются частями.</summary>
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

    /// <summary>Создаёт клиент.</summary>
    /// <param name="apiKey">Ключ из кабинета https://priceapi.ru/cabinet/keys (pa_...).</param>
    /// <param name="options">Адрес, таймаут и ожидание; значения по умолчанию подходят.</param>
    /// <param name="httpClient">Свой HttpClient (например, из IHttpClientFactory); его Timeout не используется.</param>
    public PriceApiClient(string apiKey, PriceApiClientOptions? options = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Нужен ключ API", nameof(apiKey));
        this.apiKey = apiKey.Trim();
        this.options = options ?? new PriceApiClientOptions();
        baseUrl = this.options.BaseUrl.TrimEnd('/');
        ownsHttp = httpClient == null;
        http = httpClient ?? new HttpClient();
        if (ownsHttp) http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// Цена, наличие, название и продавец товара по ссылке на его страницу (POST /v1/price). Тратит 1 запрос,
    /// или 2 за цену с применённым городом; сколько потрачено — в <see cref="PriceResult.Cost"/>. Если страница загрузилась, а цены на ней нет («цена по запросу»), это обычный ответ: Price = null, PriceError
    /// говорит почему, остальные поля — что нашлось; лимит такой ответ не тратит.
    /// </summary>
    /// <param name="url">Ссылка на страницу товара.</param>
    /// <param name="options">Город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    /// <exception cref="PriceApiPageException">422: страница не загрузилась или это не страница товара (not_loaded, invalid_page, not_found...).</exception>
    /// <exception cref="PriceApiTimeoutException">Страница ещё грузилась, когда истёк таймаут.</exception>
    /// <exception cref="PriceApiException">Любая другая ошибка: invalid_key, no_subscription, quota_exceeded, invalid_url...</exception>
    public Task<PriceResult> GetPriceAsync(string url, PriceOptions? options = null, CancellationToken cancellationToken = default) =>
        GetProductPageAsync<PriceResult>("/v1/price", url, options, cancellationToken);

    /// <summary>
    /// Описание товара по ссылке (POST /v1/details): фото, текст, бренд, артикулы, категории, характеристики,
    /// таблицы размеров, размеры и цвета с ценой и наличием, предложения других продавцов. Та же загрузка страницы,
    /// что и для цены: после <see cref="GetPriceAsync"/> той же ссылки ответ приходит сразу. Тратит 1 запрос
    /// (<see cref="DetailsResult.Cost"/>).
    /// </summary>
    /// <param name="url">Ссылка на страницу товара.</param>
    /// <param name="options">Город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    /// <remarks>
    /// Страница загрузилась, а описания на ней нет — обычный ответ: DetailsError говорит почему (no_details), в Details —
    /// то немногое, что нашлось (категории, артикул), или null; лимит не тратит, Cost = 0.
    /// </remarks>
    /// <exception cref="PriceApiPageException">422: страница не загрузилась или это не страница товара.</exception>
    /// <exception cref="PriceApiTimeoutException">Страница ещё грузилась, когда истёк таймаут.</exception>
    /// <exception cref="PriceApiException">Любая другая ошибка.</exception>
    public Task<DetailsResult> GetDetailsAsync(string url, PriceOptions? options = null, CancellationToken cancellationToken = default) =>
        GetProductPageAsync<DetailsResult>("/v1/details", url, options, cancellationToken);

    /// <summary>
    /// Цена и описание товара одним ответом (POST /v1/product). Тратит запросы цены (1, или 2 с применённым
    /// городом) и 1 за описание, каждое — только если оно есть; сколько потрачено — в <see cref="ProductResult.Cost"/>. Если цены нет, а описание есть, Price = null и PriceError говорит почему.
    /// </summary>
    /// <param name="url">Ссылка на страницу товара.</param>
    /// <param name="options">Город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    /// <remarks>Нет ни цены, ни описания — тоже обычный ответ: Price и Details null, PriceError говорит почему; лимит не тратит.</remarks>
    /// <exception cref="PriceApiPageException">422: страница не загрузилась или это не страница товара.</exception>
    /// <exception cref="PriceApiTimeoutException">Страница ещё грузилась, когда истёк таймаут.</exception>
    /// <exception cref="PriceApiException">Любая другая ошибка.</exception>
    public Task<ProductResult> GetProductAsync(string url, PriceOptions? options = null, CancellationToken cancellationToken = default) =>
        GetProductPageAsync<ProductResult>("/v1/product", url, options, cancellationToken);

    /// <summary>Один запрос по ссылке на товар: /v1/price, /v1/details или /v1/product.</summary>
    async Task<T> GetProductPageAsync<T>(string path, string url, PriceOptions? options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("Нужна ссылка", nameof(url));
        var deadline = Deadline(options?.Timeout);
        var body = await SendAsync(HttpMethod.Post, path,
            wait => new { url, max_age = options?.MaxAge, wait, city = options?.City },
            deadline, cancellationToken).ConfigureAwait(false);
        var result = Parse<T>(body);
        // a page read without a price (or a description) comes as 422 with what was found: an answer all the same, the
        // reason in price_error (in DetailsError for the description)
        if (ReadError(body) is { } error)
        {
            if (result is PriceResult price) price.PriceError ??= error;
            else if (result is ProductResult product) product.PriceError ??= error;
            else if (result is DetailsResult details) details.DetailsError = error;
        }
        return result;
    }

    /// <summary>
    /// Цены по многим ссылкам (POST /v1/prices, частями по 100). Ждёт, пока не останется ссылок в статусе
    /// pending, повторяя запрос только для них. Каждая ссылка со статусом ok тратит 1 запрос (2 с применённым городом,
    /// <see cref="PricesItem.Cost"/>). Каждая ссылка возвращается один раз, со статусом ok или error,
    /// в порядке запроса (одинаковые ссылки — один раз; <see cref="PricesItem.Url"/> — нормализованная ссылка).
    /// </summary>
    /// <param name="urls">Ссылки на страницы товаров.</param>
    /// <param name="options">Город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    /// <exception cref="PriceApiTimeoutException">Часть страниц ещё грузилась; готовые ссылки — в PartialResults.</exception>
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
                        $"PriceAPI: страниц ещё загружалось, когда истёк таймаут: {pending.Count}", all);
                }
            }
            all.AddRange(order);
        }
        return all;
    }

    /// <summary>
    /// Страница результатов поиска магазина (POST /v1/search). Тратит 1 запрос за каждые 10 товаров страницы,
    /// вдвое больше с применённым городом (<see cref="SearchResult.Cost"/>).
    /// </summary>
    /// <param name="site">Домен магазина, например wildberries.ru.</param>
    /// <param name="query">Что искать.</param>
    /// <param name="options">Страница, город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public async Task<SearchResult> SearchAsync(string site, string query, ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(site)) throw new ArgumentException("Нужен сайт", nameof(site));
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Нужен текст запроса", nameof(query));
        var body = await SendAsync(HttpMethod.Post, "/v1/search",
            wait => new { site, query, page = options?.Page, city = options?.City, max_age = options?.MaxAge, wait },
            Deadline(options?.Timeout), cancellationToken).ConfigureAwait(false);
        return Parse<SearchResult>(body);
    }

    /// <summary>
    /// Страница товаров категории магазина по её ссылке (POST /v1/category). Тратит 1 запрос за каждые 10 товаров
    /// страницы, вдвое больше с применённым городом (<see cref="CategoryResult.Cost"/>).
    /// </summary>
    /// <param name="categoryUrl">Ссылка на категорию, как в браузере.</param>
    /// <param name="options">Страница, город, max_age, таймаут.</param>
    /// <param name="cancellationToken">Отмена.</param>
    public async Task<CategoryResult> GetCategoryAsync(string categoryUrl, ListOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(categoryUrl)) throw new ArgumentException("Нужна ссылка", nameof(categoryUrl));
        var body = await SendAsync(HttpMethod.Post, "/v1/category",
            wait => new { url = categoryUrl, page = options?.Page, city = options?.City, max_age = options?.MaxAge, wait },
            Deadline(options?.Timeout), cancellationToken).ConfigureAwait(false);
        return Parse<CategoryResult>(body);
    }

    /// <summary>Сайты, где работают поиск и категории, и ключи городов (GET /v1/sites). Не тратит лимит.</summary>
    public async Task<SitesInfo> GetSitesAsync(CancellationToken cancellationToken = default) =>
        Parse<SitesInfo>(await SendAsync(HttpMethod.Get, "/v1/sites", null, Deadline(null), cancellationToken).ConfigureAwait(false));

    /// <summary>Тариф и сколько ответов осталось в этом месяце (GET /v1/account). Не тратит лимит.</summary>
    public async Task<AccountInfo> GetAccountAsync(CancellationToken cancellationToken = default) =>
        Parse<AccountInfo>(await SendAsync(HttpMethod.Get, "/v1/account", null, Deadline(null), cancellationToken).ConfigureAwait(false));

    /// <summary>Освобождает HttpClient, если клиент создал его сам.</summary>
    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }

    /// <summary>Момент, после которого ждать больше нельзя.</summary>
    DateTimeOffset Deadline(TimeSpan? timeout) => options.Now() + (timeout ?? options.Timeout);

    /// <summary>
    /// Один вызов API со всем ожиданием: 202 — пауза retry_after и тот же запрос; 429 rate_limited, 5xx
    /// и сетевой сбой — пауза и повтор; 200 — тело ответа; всё остальное — исключение.
    /// </summary>
    async Task<string> SendAsync(HttpMethod method, string path, Func<int, object>? makeBody, DateTimeOffset deadline, CancellationToken ct)
    {
        var failures = 0;
        while (true)
        {
            var left = deadline - options.Now();
            if (left <= TimeSpan.Zero) throw new PriceApiTimeoutException("PriceAPI: истёк таймаут");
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
                    // сетевой сбой или зависшее соединение: повтор с растущей паузой
                    failures++;
                    if (!await PauseAsync(Backoff(failures), deadline, ct).ConfigureAwait(false))
                        throw new PriceApiTimeoutException("PriceAPI: нет ответа до истечения таймаута: " + e.Message, null, e);
                    continue;
                }
            }

            if (status == 200) return text;
            // 422 of a product page that loaded: the answer with what was found on it (a price on request, no description)
            if (status == 422 && ProductPaths.Contains(path) && PageRead(text)) return text;

            var error = ReadError(text);
            var retryAfter = ReadRetryAfter(text) ?? retryAfterHeader;

            if (status == 202)
            {
                // страница ещё грузится: ждём, сколько сказал API, и повторяем тот же запрос
                if (!await PauseAsync(retryAfter ?? options.RetryDelay, deadline, ct).ConfigureAwait(false))
                    throw new PriceApiTimeoutException("PriceAPI: страница ещё загружалась, когда истёк таймаут");
                continue;
            }

            if (status == 429 && error?.Code == "rate_limited" || status >= 500)
            {
                failures++;
                var pause = retryAfter ?? (status == 429 ? TimeSpan.FromSeconds(10) : Backoff(failures));
                if (!await PauseAsync(pause, deadline, ct).ConfigureAwait(false))
                    throw Error(status, error, text, ProductPaths.Contains(path));
                continue;
            }

            throw Error(status, error, text, ProductPaths.Contains(path));
        }
    }

    /// <summary>Растущая пауза после сбоя: 5, 10, 20, 30 секунд.</summary>
    TimeSpan Backoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(30, options.RetryDelay.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 5))));

    /// <summary>Ждёт, если пауза не выйдет за срок; иначе возвращает false.</summary>
    async Task<bool> PauseAsync(TimeSpan pause, DateTimeOffset deadline, CancellationToken ct)
    {
        if (pause < TimeSpan.Zero) pause = TimeSpan.Zero;
        if (options.Now() + pause >= deadline) return false;
        await options.Delay(pause, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Пути запросов по ссылке на товар: их 422 несёт то, что нашлось на странице.</summary>
    static readonly HashSet<string> ProductPaths = new() { "/v1/price", "/v1/details", "/v1/product" };

    /// <summary>Исключение по ответу с ошибкой; для 422 товара — с заголовком загруженной страницы.</summary>
    static PriceApiException Error(int status, ApiErrorInfo? error, string text, bool productPage)
    {
        var code = error?.Code is { Length: > 0 } c ? c : "http_" + status;
        var message = $"PriceAPI {status} {code}: {error?.Message ?? Short(text)}";
        return status == 422 && productPage
            ? new PriceApiPageException(code, message, error?.PageTitle, text)
            : new PriceApiException(status, code, message, text);
    }

    /// <summary>
    /// true — 422 о странице товара, которая загрузилась, но без цены или описания: в ответе есть поле title
    /// (у страницы, что не загрузилась, его нет).
    /// </summary>
    static bool PageRead(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("title", out _);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Объект error из ответа, если он есть.</summary>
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

    /// <summary>retry_after из тела ответа, если он есть.</summary>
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

    /// <summary>Разбирает JSON ответа.</summary>
    static T Parse<T>(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException("empty answer");
        }
        catch (JsonException)
        {
            throw new PriceApiException(200, "invalid_answer", "PriceAPI: ответ — не тот JSON, что ожидался: " + Short(text), text);
        }
    }

    /// <summary>Начало длинного текста для сообщения об ошибке.</summary>
    static string Short(string text) => text.Length > 300 ? text.Substring(0, 300) + "..." : text;

    /// <summary>Ответ /v1/prices.</summary>
    sealed class PricesAnswer
    {
        [JsonPropertyName("results")] public List<PricesItem> Results { get; set; } = new();
        [JsonPropertyName("pending")] public int Pending { get; set; }
        [JsonPropertyName("retry_after")] public int? RetryAfter { get; set; }
    }
}
