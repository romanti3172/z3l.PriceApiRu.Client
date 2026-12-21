# z3l-priceapiru-client — клиент PriceAPI для Python

Цена, наличие, описание, размеры и предложения продавцов товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Python 3.10+, без зависимостей.

## Установка

```
pip install z3l-priceapiru-client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент спит `retry_after`
секунд и повторяет запрос. Наружу приходит либо ответ, либо исключение.

```python
from priceapiru import PriceApiClient, PageError, PendingTimeout, PriceApiError, Stock

api = PriceApiClient("pa_ваш_ключ", timeout=180)  # timeout: сколько всего ждать, с учётом догрузки страницы

try:
    p = api.price("https://www.wildberries.ru/catalog/1859943327/detail.aspx")
    if p.price is None and p.price_error:
        # страница загрузилась, но цены нет («цена по запросу»): название, наличие, продавец — в ответе
        print("нет цены:", p.price_error.code, p.title, p.stock)
    else:
        print(p.title, p.price, p.currency, "было", p.old_price, p.stock, "продавец", p.seller)
    if p.stock == Stock.IN_STOCK:
        print("можно купить")
except PageError as e:
    # страница не загрузилась (not_loaded), защита от ботов (invalid_page), страницы нет (not_found)
    print("страница не загрузилась:", e.code, e.page_title)
except PendingTimeout:
    print("страница не успела загрузиться — повторите позже")
except PriceApiError as e:
    # e.status и e.code: 401 invalid_key, 402 no_subscription, 429 quota_exceeded, 400 invalid_url...
    print(e)
```

Страница без цены — обычный ответ с `price = None` и причиной в `price_error` (`no_price`,
`price_not_in_text`...); лимит такой ответ не тратит. `price = None` без `price_error` — товара нет в наличии.

`stock` — одно из `in_stock`, `on_order` (под заказ), `in_transit` (в пути), `offline_only` (только в магазинах
сети), `reserved` (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), `out_of_stock`, `unknown`; константы — в `Stock`.

## Описание товара

`api.details(url)` — фото, текст, бренд, артикулы, категории, характеристики, таблицы размеров, размеры и цвета
с ценой и наличием, предложения других продавцов. `api.product(url)` — цена и описание одним ответом.
Все три метода берут одну и ту же загрузку страницы: после цены описание той же ссылки приходит сразу.
Цена тратит 1 запрос (2 с применённым городом), описание — 1, `product` — запросы цены и 1 за описание, если
оно есть; сколько потрачено, — в `cost` ответа. Страница без описания — обычный ответ, бесплатно: `details_error`
говорит почему, в `details` — то немногое, что нашлось (категории, артикул), или `None`; в `product` без цены
`price = None` и `price_error` говорит почему. У характеристик недвижимости и авто есть постоянный ключ
(`spec.key`: `area`, `rooms`, `year`, `mileage`...) и значение числом (`spec.number`) или кодом (`spec.code`).

```python
d = api.details(url)
if d.details:
    print("бренд", d.details.brand, "артикул", d.details.sku)
    for v in d.details.variants or []:
        print(v.color, v.size, v.size_alt, v.price, d.currency, v.stock)
    for o in d.details.offers or []:
        print(o.seller, o.price, d.currency)

both = api.product(url)
if both.price is None:
    print("цены нет:", both.price_error.code if both.price_error else None)
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы.

```python
for item in api.prices(["https://...", "https://..."]):
    print(item.url, item.price if item.ok else item.error.code)
```

Если таймаут истёк, а часть страниц ещё грузится, клиент бросает `PendingTimeout`.
Готовые ссылки лежат в `e.partial_results`.

## Поиск, категории, лимит

```python
found = api.search("wildberries.ru", "ноутбук", page=1)
for item in found.items:
    print(item.title, item.price, item.url)

category = api.category("https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/")
print(api.account().requests_left)
print(api.sites().search)
```

Поиск и категория тратят 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (`cost`).
Если запрос — название бренда и магазин (dns-shop.ru) показал страницу бренда вместо поиска, в `found.warnings` —
предупреждение `WarningCode.BRAND_PAGE`: в `items` — те немногие товары, что на этой странице, а в `links`
предупреждения — ссылки на категории бренда (их товары — через `api.category()`).

Город: `api.price(url, city="spb")`. Работает только на сайтах из `api.sites().city_sites`; цена для города,
отличного от города сайта по умолчанию, стоит 2 запроса. На остальных сайтах ответ приходит без города,
с предупреждением в `warnings` (коды `WarningCode.CITY_NOT_SUPPORTED`, `WarningCode.CITY_NOT_AVAILABLE`) —
это не ошибка. На urltoprice.com городов нет.
Исходный JSON любого ответа — в `.raw`.

## Настройки

`PriceApiClient(api_key, base_url="https://priceapi.ru", timeout=300, wait=60, retry_delay=5)`:

- `base_url`: `https://urltoprice.com` — международный сайт;
- `timeout`: общее время на вызов в секундах, с ожиданием и повторами;
- `wait`: сколько секунд сервер держит один запрос, ожидая страницу (0..120);
- `retry_delay`: пауза перед повтором, если API не сказал, сколько ждать;
- `transport`: замена HTTP-слоя (прокси, свои сессии, тесты).

## Тесты

```
python -m unittest discover -s tests
```

Тесты работают на подменённом HTTP, к priceapi.ru не обращаются.
