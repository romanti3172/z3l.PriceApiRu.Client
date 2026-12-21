# z3l.PriceApiRu.Client — клиент PriceAPI для .NET

Цена, наличие, описание, размеры и предложения продавцов товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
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
    if (p.Price == null && p.PriceError != null)
        // страница загрузилась, но цены нет («цена по запросу»): лимит не тратится, остальные поля — что нашлось
        Console.WriteLine($"{p.Title}: нет цены ({p.PriceError.Code}), {p.Stock}");
    else
        Console.WriteLine($"{p.Title}: {p.Price} {p.Currency} (было {p.OldPrice}), {p.Stock}, продавец {p.Seller}");
}
catch (PriceApiPageException e)
{
    // страница не загрузилась или это не товар: not_loaded, invalid_page, not_found...
    Console.WriteLine($"{e.Code}: {e.PageTitle}");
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

`Stock` — одно из `in_stock`, `on_order` (под заказ), `in_transit` (в пути), `offline_only` (только в магазинах
сети), `reserved` (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), `out_of_stock`, `unknown`; константы — в `StockStates`.

## Описание товара

`GetDetailsAsync` — фото, текст, бренд, артикулы, категории, характеристики, таблицы размеров, размеры и цвета
с ценой и наличием, предложения других продавцов. `GetProductAsync` — цена и описание одним ответом.
Все три метода берут одну и ту же загрузку страницы: после цены описание той же ссылки приходит сразу.
Цена тратит 1 запрос (2 — с применённым городом), описание — 1, сколько ушло — в `Cost`. Страница без описания —
обычный ответ: причина в `DetailsError` (`no_details`), в `Details` — то немногое, что нашлось (категории, артикул),
или null; бесплатно, `Cost = 0`.

```csharp
var d = await api.GetDetailsAsync(url);
Console.WriteLine($"Бренд {d.Details?.Brand}, артикул {d.Details?.Sku}");
foreach (var v in d.Details?.Variants ?? new())
    Console.WriteLine($"{v.Color} {v.Size} ({v.SizeAlt}): {v.Price} {d.Currency}, {v.Stock}");
foreach (var o in d.Details?.Offers ?? new())
    Console.WriteLine($"{o.Seller}: {o.Price} {d.Currency}");

var both = await api.GetProductAsync(url);
if (both.Price == null) Console.WriteLine($"Цены нет: {both.PriceError?.Code}");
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

Поиск и категория тратят 1 запрос за каждые 10 товаров страницы, вдвое больше с городом (`found.Cost`).
Если запрос — название бренда и магазин (dns-shop.ru) показал страницу бренда вместо поиска, в `found.Warnings` —
предупреждение `WarningCodes.BrandPage`: в `Items` — те немногие товары, что на этой странице, а в `Links`
предупреждения — ссылки на категории бренда (их товары — через `GetCategoryAsync`).

Город: `new PriceOptions { City = "spb" }` (для поиска и категорий — `ListOptions`). Он работает только на сайтах
из `sites.CitySites`; на остальных ответ обычный, без города, с предупреждением в `Warnings`
(`WarningCodes.CityNotSupported` или `CityNotAvailable`). Цена с применённым городом стоит 2 запроса.
На urltoprice.com городов нет.

```csharp
var p = await api.GetPriceAsync(url, new PriceOptions { City = "spb" });
foreach (var w in p.Warnings ?? new()) Console.WriteLine($"{w.Code}: {w.Message}");
Console.WriteLine($"Потрачено запросов: {p.Cost}");
```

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
