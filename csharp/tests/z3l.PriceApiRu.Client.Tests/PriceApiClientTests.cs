using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace z3l.PriceApiRu.Client.Tests;

/// <summary>Все запросы идут в подменённый обработчик: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.</summary>
public class PriceApiClientTests
{
    const string Url = "https://shop.example.ru/product/1";
    const string PriceJson = """
        {"url":"https://shop.example.ru/product/1","price":12990.00,"old_price":15990,"currency":"RUB","stock":"in_stock",
         "title":"Phone","seller":"Acme Store","source":"jsonld","city":null,
         "checked_at":"2026-10-31T20:15:04Z"}
        """;

    /// <summary>Поддельный HTTP: очередь ответов (код 0 — сетевой сбой) и записанные запросы.</summary>
    sealed class Fake : HttpMessageHandler
    {
        public readonly Queue<(int Status, string Body, int? RetryAfter)> Answers = new();
        public readonly List<(string Method, string Path, string? Body, string? Auth)> Requests = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Content == null ? null : await request.Content.ReadAsStringAsync(ct),
                request.Headers.Authorization?.ToString()));
            if (Answers.Count == 0) throw new InvalidOperationException("no more fake answers");
            var (status, body, retryAfter) = Answers.Dequeue();
            if (status == 0) throw new HttpRequestException("connection reset");
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter != null) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfter.Value));
            return response;
        }
    }

    readonly Fake fake = new();
    readonly List<TimeSpan> pauses = new();
    DateTimeOffset now = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Клиент, который ходит в поддельный HTTP и спит по поддельным часам.</summary>
    PriceApiClient Client(TimeSpan? timeout = null) => new("pa_test", new PriceApiClientOptions
    {
        Timeout = timeout ?? TimeSpan.FromMinutes(5),
        Now = () => now,
        Delay = (d, _) => { pauses.Add(d); now += d; return Task.CompletedTask; },
    }, new HttpClient(fake));

    /// <summary>Цена: ждёт pending и повторяет тот же запрос.</summary>
    [Fact]
    public async Task Price_waits_for_pending_and_repeats_the_same_request()
    {
        fake.Answers.Enqueue((202, """{"url":"x","status":"pending","message":"loading","retry_after":7}""", 7));
        fake.Answers.Enqueue((202, """{"url":"x","status":"pending","message":"loading","retry_after":3}""", 3));
        fake.Answers.Enqueue((200, PriceJson, null));

        var price = await Client().GetPriceAsync(Url, new PriceOptions { City = "spb" });

        Assert.Equal(12990m, price.Price);
        Assert.Equal(15990m, price.OldPrice);
        Assert.Equal("RUB", price.Currency);
        Assert.Equal(StockStates.InStock, price.Stock);
        Assert.Equal("Acme Store", price.Seller);
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 20, 15, 4, TimeSpan.Zero), price.CheckedAt);
        Assert.Equal(new[] { TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(3) }, pauses);
        Assert.Equal(3, fake.Requests.Count);
        Assert.All(fake.Requests, r =>
        {
            Assert.Equal("POST", r.Method);
            Assert.Equal("/v1/price", r.Path);
            Assert.Equal("Bearer pa_test", r.Auth);
            using var body = JsonDocument.Parse(r.Body!);
            Assert.Equal(Url, body.RootElement.GetProperty("url").GetString());
            Assert.Equal("spb", body.RootElement.GetProperty("city").GetString());
            Assert.Equal(60, body.RootElement.GetProperty("wait").GetInt32());
        });
    }

    /// <summary>Pending дольше таймаута — ошибка timeout.</summary>
    [Fact]
    public async Task Price_pending_past_the_timeout_throws_timeout()
    {
        for (var i = 0; i < 10; i++) fake.Answers.Enqueue((202, """{"status":"pending","retry_after":10}""", 10));

        var e = await Assert.ThrowsAsync<PriceApiTimeoutException>(() => Client(TimeSpan.FromSeconds(25)).GetPriceAsync(Url));

        Assert.Equal("timeout", e.Code);
        Assert.Equal(3, fake.Requests.Count); // в 0, 10 и 20 с; следующая пауза вышла бы за 25 с
    }

    /// <summary>Нет цены — обычный ответ: price null, причина в PriceError, остальное — что нашлось на странице.</summary>
    [Fact]
    public async Task Price_no_price_is_an_answer_with_price_error()
    {
        fake.Answers.Enqueue((422, """
            {"url":"https://shop.example.ru/product/1","price":null,"currency":null,"stock":"in_stock","title":"Price on request",
             "seller":null,"error":{"code":"no_price","message":"No price on the page","page_title":"Price on request"}}
            """, null));

        var p = await Client().GetPriceAsync(Url);

        Assert.Null(p.Price);
        Assert.Equal("no_price", p.PriceError!.Code);
        Assert.Equal("Price on request", p.PriceError.PageTitle);
        Assert.Equal("Price on request", p.Title);
        Assert.Equal(StockStates.InStock, p.Stock);
        Assert.Single(fake.Requests);
    }

    /// <summary>Страница не загрузилась — исключение с заголовком того, что пришло.</summary>
    [Fact]
    public async Task Price_page_not_loaded_is_a_page_exception()
    {
        fake.Answers.Enqueue((422, """
            {"url":"https://shop.example.ru/product/1","error":{"code":"invalid_page","message":"Bot protection","page_title":"Just a moment..."}}
            """, null));

        var e = await Assert.ThrowsAsync<PriceApiPageException>(() => Client().GetPriceAsync(Url));

        Assert.Equal(422, e.StatusCode);
        Assert.Equal("invalid_page", e.Code);
        Assert.Equal("Just a moment...", e.PageTitle);
    }

    /// <summary>Ответ с ценой — без PriceError.</summary>
    [Fact]
    public async Task Price_with_a_price_has_no_price_error()
    {
        fake.Answers.Enqueue((200, PriceJson, null));
        Assert.Null((await Client().GetPriceAsync(Url)).PriceError);
    }

    /// <summary>Наличие reserved: единственный экземпляр зарезервирован.</summary>
    [Fact]
    public async Task Price_reads_reserved_stock()
    {
        fake.Answers.Enqueue((200, PriceJson.Replace("\"in_stock\"", "\"reserved\""), null));
        Assert.Equal(StockStates.Reserved, (await Client().GetPriceAsync(Url)).Stock);
    }

    /// <summary>Описание: размеры, предложения, таблицы; запрос — POST /v1/details.</summary>
    [Fact]
    public async Task Details_reads_variants_and_offers()
    {
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","title":"Dress","seller":"Shop","currency":"RUB",
             "details":{"image":"https://i/1.jpg","images":["https://i/1.jpg"],"description":"Text","brand":"Acme","mpn":null,"sku":"A1","rating":4.7,"reviews":55,
               "categories":["Women","Dresses"],"specs":[{"name":"Material","value":"Cotton"}],
               "tables":[{"title":"Sizes","columns":["RU","INT"],"rows":[["48","M"]]}],
               "variants":[{"url":null,"color":"Red","size":"48","size_alt":"M","current":true,"price":1990,"old_price":2990,"stock":"offline_only","quantity":3,"image":null,"specs":[{"name":"Масса, кг","value":"8.7"}]}],
               "offers":[{"url":"https://shop.example.ru/product/1?seller=2","seller":"Other","current":false,"price":2100,"old_price":null,"stock":"in_stock","quantity":null}]},
             "city":"moscow","checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var d = await Client().GetDetailsAsync(Url);

        Assert.Equal("/v1/details", Assert.Single(fake.Requests).Path);
        Assert.Equal("Dress", d.Title);
        Assert.Equal("Shop", d.Seller);
        Assert.Equal("Acme", d.Details!.Brand);
        Assert.Equal("Cotton", d.Details.Specs![0].Value);
        Assert.Equal(4.7m, d.Details.Rating);
        Assert.Equal(55, d.Details.Reviews);
        Assert.Equal("M", d.Details.Tables![0].Rows![0][1]);
        var v = Assert.Single(d.Details.Variants!);
        Assert.True(v.Current);
        Assert.Equal("M", v.SizeAlt);
        Assert.Equal("8.7", Assert.Single(v.Specs!).Value);
        Assert.Equal(1990m, v.Price);
        Assert.Equal(StockStates.OfflineOnly, v.Stock);
        Assert.Equal(3, v.Quantity);
        var o = Assert.Single(d.Details.Offers!);
        Assert.Equal("Other", o.Seller);
        Assert.False(o.Current);
        Assert.Equal(2100m, o.Price);
    }

    /// <summary>Страница без описания — обычный ответ с Details = null.</summary>
    [Fact]
    public async Task Details_no_details_is_an_answer_without_details()
    {
        fake.Answers.Enqueue((422, """
            {"url":"https://shop.example.ru/product/1","currency":"RUB","title":"Phone","seller":null,"details":null,
             "city":null,"error":{"code":"no_details","message":"No description"},"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var d = await Client().GetDetailsAsync(Url);

        Assert.Equal("Phone", d.Title);
        Assert.Null(d.Details);
        Assert.Equal("no_details", d.DetailsError!.Code);
        Assert.Equal(0, d.Cost);
    }

    /// <summary>Без описания страница может нести немногое найденное: категории, оценку.</summary>
    [Fact]
    public async Task Details_no_details_keeps_what_was_found()
    {
        fake.Answers.Enqueue((422, """
            {"url":"https://shop.example.ru/product/1","currency":null,"title":"Phone","seller":null,
             "details":{"image":null,"sku":"A-1","categories":["Phones"],"specs":null,"variants":null,"offers":null},
             "city":null,"error":{"code":"no_details","message":"No description"},"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var d = await Client().GetDetailsAsync(Url);

        Assert.Equal(new[] { "Phones" }, d.Details!.Categories);
        Assert.Equal("A-1", d.Details.Sku);
        Assert.Equal("no_details", d.DetailsError!.Code);
    }

    /// <summary>Цена с городом: cost 2; город, которого у сайта нет, — предупреждение, а не ошибка.</summary>
    [Fact]
    public async Task Price_reads_cost_and_warnings()
    {
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","price":100,"old_price":null,"currency":"RUB","stock":"in_stock","title":"Phone",
             "seller":null,"source":"site","city":"spb","cost":2,"checked_at":"2026-12-20T10:00:00Z"}
            """, null));
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","price":100,"old_price":null,"currency":"RUB","stock":"in_stock","title":"Phone",
             "seller":null,"source":"site","city":null,"cost":1,
             "warnings":[{"code":"city_not_supported","message":"The city parameter is not supported for shop.example.ru"}],
             "checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var spb = await Client().GetPriceAsync(Url, new PriceOptions { City = "spb" });
        var other = await Client().GetPriceAsync(Url, new PriceOptions { City = "spb" });

        Assert.Equal(2, spb.Cost);
        Assert.Null(spb.Warnings);
        Assert.Equal(1, other.Cost);
        Assert.Equal(WarningCodes.CityNotSupported, Assert.Single(other.Warnings!).Code);
    }

    /// <summary>Характеристики с постоянным ключом несут значение числом или кодом.</summary>
    [Fact]
    public async Task Details_specs_read_key_number_and_code()
    {
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","currency":"RUB","title":"Car","seller":null,
             "details":{"specs":[{"name":"Пробег","value":"64 300 км","key":"mileage","number":64300},
                                 {"name":"Коробка","value":"автоматическая","key":"transmission","code":"at"},
                                 {"name":"Цвет","value":"белый"}]},
             "city":null,"cost":1,"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var d = await Client().GetDetailsAsync(Url);

        var specs = d.Details!.Specs!;
        Assert.Equal(("mileage", 64300m), (specs[0].Key, specs[0].Number!.Value));
        Assert.Equal(("transmission", "at"), (specs[1].Key, specs[1].Code));
        Assert.Null(specs[2].Key);
        Assert.Null(d.DetailsError);
        Assert.Equal(1, d.Cost);
    }

    /// <summary>Ни цены, ни описания — обычный ответ /v1/product с PriceError из error.</summary>
    [Fact]
    public async Task Product_without_price_and_details_is_an_answer()
    {
        fake.Answers.Enqueue((422, """
            {"url":"https://shop.example.ru/product/1","price":null,"currency":null,"stock":"on_order","title":"Fan","seller":null,"details":null,
             "city":null,"error":{"code":"no_price","message":"Price on request"},"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var p = await Client().GetProductAsync(Url);

        Assert.Null(p.Price);
        Assert.Null(p.Details);
        Assert.Equal(StockStates.OnOrder, p.Stock);
        Assert.Equal("no_price", p.PriceError!.Code);
    }

    /// <summary>Цена и описание: без цены price null и price_error.</summary>
    [Fact]
    public async Task Product_without_a_price_has_price_error_and_details()
    {
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","price":null,"old_price":null,"currency":null,"stock":"unknown","title":"Machine",
             "seller":null,"details":{"brand":"Acme","specs":[{"name":"Power","value":"5 kW"}]},"source":null,
             "price_error":{"code":"no_price","message":"Price on request"},"city":null,"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var p = await Client().GetProductAsync(Url);

        Assert.Equal("/v1/product", Assert.Single(fake.Requests).Path);
        Assert.Null(p.Price);
        Assert.Equal(StockStates.Unknown, p.Stock);
        Assert.Equal("no_price", p.PriceError!.Code);
        Assert.Equal("5 kW", p.Details!.Specs![0].Value);
    }

    /// <summary>Цена и описание одним ответом.</summary>
    [Fact]
    public async Task Product_reads_price_and_details()
    {
        fake.Answers.Enqueue((200, """
            {"url":"https://shop.example.ru/product/1","price":12990,"old_price":null,"currency":"RUB","stock":"in_transit","title":"Phone",
             "seller":"Shop","details":{"brand":"Acme"},"source":"site","price_error":null,"city":null,"checked_at":"2026-12-20T10:00:00Z"}
            """, null));

        var p = await Client().GetProductAsync(Url);

        Assert.Equal(12990m, p.Price);
        Assert.Equal(StockStates.InTransit, p.Stock);
        Assert.Equal("Shop", p.Seller);
        Assert.Equal("Acme", p.Details!.Brand);
        Assert.Null(p.PriceError);
    }

    /// <summary>Ошибки бросаются сразу, без повторов.</summary>
    [Theory]
    [InlineData(401, "invalid_key")]
    [InlineData(402, "no_subscription")]
    [InlineData(400, "invalid_url")]
    [InlineData(429, "quota_exceeded")]
    public async Task Errors_are_thrown_at_once(int status, string code)
    {
        fake.Answers.Enqueue((status, $$$"""{"error":{"code":"{{{code}}}","message":"m"}}""", null));

        var e = await Assert.ThrowsAsync<PriceApiException>(() => Client().GetPriceAsync(Url));

        Assert.Equal(status, e.StatusCode);
        Assert.Equal(code, e.Code);
        Assert.Single(fake.Requests);
        Assert.Empty(pauses);
    }

    /// <summary>Лимит в минуту, ошибка сервера и сетевой сбой повторяются.</summary>
    [Fact]
    public async Task Rate_limit_server_error_and_network_failure_are_retried()
    {
        fake.Answers.Enqueue((429, """{"error":{"code":"rate_limited","message":"m"}}""", 4));
        fake.Answers.Enqueue((503, """{"error":{"code":"unavailable","message":"m"}}""", 6));
        fake.Answers.Enqueue((0, "", null));
        fake.Answers.Enqueue((200, PriceJson, null));

        var price = await Client().GetPriceAsync(Url);

        Assert.Equal(12990m, price.Price);
        Assert.Equal(4, fake.Requests.Count);
        Assert.Equal(TimeSpan.FromSeconds(4), pauses[0]);
        Assert.Equal(TimeSpan.FromSeconds(6), pauses[1]);
    }

    /// <summary>Пакет: повторяются только ссылки в pending, порядок сохраняется.</summary>
    [Fact]
    public async Task Prices_repeat_only_the_pending_urls_and_keep_the_order()
    {
        fake.Answers.Enqueue((200, """
            {"results":[
              {"url":"https://a.ru/1","status":"ok","price":100,"currency":"RUB","stock":"in_stock","cost":1,
               "warnings":[{"code":"city_not_available","message":"m"}]},
              {"url":"https://b.ru/2","status":"pending"},
              {"url":"https://c.ru/3","status":"error","error":{"code":"not_loaded","message":"m"}}],
             "pending":1,"message":"repeat","retry_after":10}
            """, null));
        fake.Answers.Enqueue((200, """
            {"results":[{"url":"https://b.ru/2","status":"ok","price":200,"currency":"RUB","stock":"in_stock"}],"pending":0,"retry_after":null}
            """, null));

        var items = await Client().GetPricesAsync(new[] { "https://a.ru/1", "https://b.ru/2", "https://c.ru/3" });

        Assert.Equal(new[] { "https://a.ru/1", "https://b.ru/2", "https://c.ru/3" }, items.Select(x => x.Url));
        Assert.Equal(new[] { "ok", "ok", "error" }, items.Select(x => x.Status));
        Assert.Equal(200m, items[1].Price);
        Assert.Equal(1, items[0].Cost);
        Assert.Equal(WarningCodes.CityNotAvailable, Assert.Single(items[0].Warnings!).Code);
        Assert.Equal(0, items[2].Cost);
        Assert.Equal("not_loaded", items[2].Error!.Code);
        Assert.Equal(new[] { TimeSpan.FromSeconds(10) }, pauses);
        using var second = JsonDocument.Parse(fake.Requests[1].Body!);
        Assert.Equal(new[] { "https://b.ru/2" }, second.RootElement.GetProperty("urls").EnumerateArray().Select(x => x.GetString()));
    }

    /// <summary>Пакет: при таймауте отдаются готовые ссылки.</summary>
    [Fact]
    public async Task Prices_still_pending_at_the_timeout_give_the_finished_ones()
    {
        for (var i = 0; i < 5; i++)
            fake.Answers.Enqueue((200, """
                {"results":[{"url":"https://a.ru/1","status":"ok","price":1},{"url":"https://b.ru/2","status":"pending"}],"pending":1,"retry_after":10}
                """, null));

        var e = await Assert.ThrowsAsync<PriceApiTimeoutException>(() =>
            Client().GetPricesAsync(new[] { "https://a.ru/1", "https://b.ru/2" }, new PriceOptions { Timeout = TimeSpan.FromSeconds(15) }));

        Assert.Equal("https://a.ru/1", Assert.Single(e.PartialResults!).Url);
    }

    /// <summary>Пакет отправляется частями по 100.</summary>
    [Fact]
    public async Task Prices_are_sent_by_100()
    {
        var urls = Enumerable.Range(1, 150).Select(i => $"https://a.ru/{i}").ToList();
        foreach (var part in new[] { urls.Take(100), urls.Skip(100) })
            fake.Answers.Enqueue((200, JsonSerializer.Serialize(new { results = part.Select(u => new { url = u, status = "ok", price = 1 }), pending = 0 }), null));

        var items = await Client().GetPricesAsync(urls);

        Assert.Equal(urls, items.Select(x => x.Url));
        Assert.Equal(2, fake.Requests.Count);
    }

    /// <summary>Поиск ждёт pending.</summary>
    [Fact]
    public async Task Search_waits_for_pending()
    {
        fake.Answers.Enqueue((202, """{"site":"wildberries.ru","query":"ноутбук","page":1,"status":"pending","retry_after":5}""", 5));
        fake.Answers.Enqueue((200, """
            {"site":"wildberries.ru","query":"ноутбук","page":1,"city":null,"total":1000,
             "items":[{"url":"https://www.wildberries.ru/catalog/1/detail.aspx","title":"Laptop","price":50000,"currency":"RUB","rating":4.8,"reviews":12}],
             "cost":2,"warnings":[{"code":"city_not_available","message":"m"}],"checked_at":"2026-12-19T00:00:00Z"}
            """, null));

        var result = await Client().SearchAsync("wildberries.ru", "ноутбук");

        Assert.Equal(2, result.Cost);
        Assert.Equal(WarningCodes.CityNotAvailable, Assert.Single(result.Warnings!).Code);
        Assert.Equal(1000, result.Total);
        Assert.Equal(50000m, Assert.Single(result.Items).Price);
        Assert.Equal(2, fake.Requests.Count);
        Assert.All(fake.Requests, r => Assert.Equal("/v1/search", r.Path));
    }

    /// <summary>Поиск по названию бренда (dns-shop.ru): предупреждение brand_page со ссылками на категории бренда.</summary>
    [Fact]
    public async Task Search_reads_brand_page_warning_links()
    {
        fake.Answers.Enqueue((200, """
            {"site":"dns-shop.ru","query":"casio","page":1,"city":null,"total":3,
             "items":[{"url":"https://www.dns-shop.ru/product/1/","title":"Watch","price":5000,"currency":"RUB"}],
             "cost":1,"warnings":[{"code":"brand_page","message":"m","links":["https://www.dns-shop.ru/catalog/x/y/?brand=casio"]}],"checked_at":"2026-12-21T00:00:00Z"}
            """, null));

        var result = await Client().SearchAsync("dns-shop.ru", "casio");

        var w = Assert.Single(result.Warnings!);
        Assert.Equal(WarningCodes.BrandPage, w.Code);
        Assert.Equal("https://www.dns-shop.ru/catalog/x/y/?brand=casio", Assert.Single(w.Links!));
    }

    /// <summary>Ошибка категории — обычное PriceApiException.</summary>
    [Fact]
    public async Task Category_failure_is_a_plain_api_exception()
    {
        fake.Answers.Enqueue((422, """{"site":"dns-shop.ru","url":"https://www.dns-shop.ru/catalog/x/","page":1,"error":{"code":"no_products","message":"m"}}""", null));

        var e = await Assert.ThrowsAsync<PriceApiException>(() => Client().GetCategoryAsync("https://www.dns-shop.ru/catalog/x/"));

        Assert.IsNotType<PriceApiPageException>(e);
        Assert.Equal("no_products", e.Code);
    }

    /// <summary>Аккаунт читается.</summary>
    [Fact]
    public async Task Account_is_read()
    {
        fake.Answers.Enqueue((200, """{"plan":"trial","active":true,"paid_until":null,"requests_limit":1000,"requests_used":10,"requests_left":990,"per_minute":60}""", null));

        var account = await Client().GetAccountAsync();

        Assert.Equal("trial", account.Plan);
        Assert.Equal(990, account.RequestsLeft);
        Assert.Equal("GET", fake.Requests[0].Method);
        Assert.Equal("/v1/account", fake.Requests[0].Path);
    }
}
