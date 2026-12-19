# z3l-priceapiru-client — клиент PriceAPI для Python

Цена, наличие, фото и характеристики товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Python 3.10+, без зависимостей.

## Установка

```
pip install z3l-priceapiru-client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент спит `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо исключение.

```python
from priceapiru import PriceApiClient, PageError, PendingTimeout, PriceApiError

api = PriceApiClient("pa_ваш_ключ", timeout=180)  # timeout: сколько всего ждать, с учётом догрузки страницы

try:
    p = api.price("https://www.wildberries.ru/catalog/1859943327/detail.aspx")
    print(p.title, p.price, p.currency, "было", p.old_price, p.stock)
    print("бренд", p.details.brand if p.details else None)
except PageError as e:
    # страница не загрузилась (not_loaded...) или на ней нет цены (no_price): что нашлось — в e.partial
    print("нет цены:", e.code, e.partial.title if e.partial else None)
except PendingTimeout:
    print("страница не успела загрузиться — повторите позже")
except PriceApiError as e:
    # e.status и e.code: 401 invalid_key, 402 no_subscription, 429 quota_exceeded, 400 invalid_url...
    print(e)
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

Город (на сайтах, где цена от него зависит): `api.price(url, city="spb")`.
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
