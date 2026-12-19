# z3l.PriceApiRu.Client — клиент PriceAPI для .NET

Цена, наличие, фото и характеристики товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Работает на .NET 8+ и .NET Framework 4.6.2+ (netstandard2.0).

## Установка

```
dotnet add package z3l.PriceApiRu.Client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо исключение.

```csharp
using z3l.PriceApiRu.Client;

using var api = new PriceApiClient("pa_ваш_ключ", new PriceApiClientOptions
{
    Timeout = TimeSpan.FromMinutes(3), // сколько всего ждать, с учётом догрузки страницы
});

try
{
    var p = await api.GetPriceAsync("https://www.wildberries.ru/catalog/1859943327/detail.aspx");
    Console.WriteLine($"{p.Title}: {p.Price} {p.Currency} (было {p.OldPrice}), {p.Stock}");
    Console.WriteLine($"Бренд {p.Details?.Brand}, артикул {p.Details?.Sku}");
}
catch (PriceApiPageException e) when (e.Code == "no_price")
{
    // страница загрузилась, но цены нет («цена по запросу»): то, что нашлось, — в e.Partial
    Console.WriteLine($"Нет цены: {e.Partial?.Title}");
}
catch (PriceApiTimeoutException)
{
    Console.WriteLine("Страница не успела загрузиться — повторите позже");
}
catch (PriceApiException e)
{
    // e.StatusCode и e.Code: 401 invalid_key, 402 no_subscription, 429 quota_exceeded, 400 invalid_url...
    Console.WriteLine(e.Message);
}
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы.

```csharp
var items = await api.GetPricesAsync(new[] { "https://...", "https://..." });
foreach (var item in items)
    Console.WriteLine(item.IsOk ? $"{item.Url}: {item.Price}" : $"{item.Url}: {item.Error?.Code}");
```

Если таймаут истёк, а часть страниц ещё грузится, клиент бросает `PriceApiTimeoutException`.
Готовые ссылки лежат в `PartialResults`.

## Поиск, категории, лимит

```csharp
var found = await api.SearchAsync("wildberries.ru", "ноутбук", new ListOptions { Page = 1 });
var category = await api.GetCategoryAsync("https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/");
var account = await api.GetAccountAsync();   // account.RequestsLeft
var sites = await api.GetSitesAsync();        // где работают поиск и категории, ключи городов
```

Город (на сайтах, где цена от него зависит): `new PriceOptions { City = "spb" }`.

## Настройки

| Свойство | По умолчанию | Что это |
|---|---|---|
| `BaseUrl` | `https://priceapi.ru` | `https://urltoprice.com` — международный сайт |
| `Timeout` | 5 минут | общее время на вызов с ожиданием и повторами |
| `Wait` | 60 | сколько секунд сервер держит один запрос, ожидая страницу (0..120) |
| `RetryDelay` | 5 с | пауза перед повтором, если API не сказал, сколько ждать |

Свой `HttpClient` (например, из `IHttpClientFactory`) передаётся третьим аргументом конструктора.

## Тесты

```
dotnet test
```

Тесты работают на подменённом HTTP, к priceapi.ru не обращаются.
