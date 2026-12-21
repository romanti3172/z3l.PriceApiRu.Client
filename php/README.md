# z3l/priceapiru-client — клиент PriceAPI для PHP

Цена, наличие, описание, размеры и предложения продавцов товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
PHP 8.1+, нужны расширения curl и json.

## Установка

```
composer require z3l/priceapiru-client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо ответ, либо исключение. Ответы — ассоциативные массивы
с полями из [документации](https://priceapi.ru/docs).

```php
use Z3l\PriceApiRu\Client;
use Z3l\PriceApiRu\PageException;
use Z3l\PriceApiRu\PendingTimeoutException;
use Z3l\PriceApiRu\PriceApiException;
use Z3l\PriceApiRu\Stock;

$api = new Client('pa_ваш_ключ', ['timeout' => 180]); // сколько всего ждать, с учётом догрузки страницы

try {
    $p = $api->price('https://www.wildberries.ru/catalog/1859943327/detail.aspx');
    if (($p['price_error'] ?? null) !== null) {
        // страница загрузилась, но цены нет («цена по запросу»); лимит такой ответ не тратит
        echo "Нет цены: {$p['price_error']['code']}, {$p['title']}, {$p['stock']}\n";
    } else {
        echo "{$p['title']}: {$p['price']} {$p['currency']}, {$p['stock']}, продавец ", $p['seller'] ?? '-', "\n";
    }
    if ($p['stock'] === Stock::IN_STOCK) {
        echo "Можно купить\n";
    }
} catch (PageException $e) {
    // страница не загрузилась (not_loaded), защита от ботов (invalid_page), нет такой страницы (not_found)
    echo 'Не загрузилась: ', $e->getErrorCode(), ' ', $e->getPageTitle() ?? '', "\n";
} catch (PendingTimeoutException $e) {
    echo "Страница не успела загрузиться — повторите позже\n";
} catch (PriceApiException $e) {
    // getStatus() и getErrorCode(): 401 invalid_key, 402 no_subscription, 429 quota_exceeded...
    echo $e->getMessage(), "\n";
}
```

`stock` — одно из `in_stock`, `on_order` (под заказ), `in_transit` (в пути), `offline_only` (только в магазинах
сети), `reserved` (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), `out_of_stock`, `unknown`; константы — в классе `Stock`.

`cost` — сколько запросов лимита занял ответ: цена — 1, или 2, если применён город; 0 — ответ без цены, бесплатный.
`warnings` есть только когда нужны: список `['code' => ..., 'message' => ...]`, коды — константы класса `Warning`
(`city_not_supported`, `city_not_available`). Это не ошибка, а обычный ответ.

## Описание товара

`details()` — фото, текст, бренд, артикулы, категории, характеристики, таблицы размеров, размеры и цвета
с ценой и наличием, предложения других продавцов. `product()` — цена и описание одним ответом.
Все три метода берут одну и ту же загрузку страницы: после цены описание той же ссылки приходит сразу.
Описание тратит 1 запрос, цена — 1 (2 с применённым городом), `product()` — цену плюс 1 за описание, каждое —
только если оно есть; сколько потрачено — в `cost`. Страница без описания — обычный ответ, бесплатно (`cost` = 0):
`details_error` с причиной (`no_details`), в `details` — то немногое, что нашлось (категории, артикул), или null;
в `product()` без цены — `price` = null и `price_error` с причиной.

У характеристик (`specs`) недвижимости и авто, кроме `name` и `value`, — постоянный `key` (`area`, `rooms`,
`year`, `mileage`...) и значение числом (`number`: 64.3 для «64,3 м²») или кодом (`code`: `at` для «автоматическая»).

```php
$d = $api->details($url);
echo 'Бренд: ', $d['details']['brand'] ?? '-', ', артикул: ', $d['details']['sku'] ?? '-', "\n";
foreach ($d['details']['variants'] ?? [] as $v) {
    echo "{$v['color']} {$v['size']} ({$v['size_alt']}): {$v['price']} {$d['currency']}, {$v['stock']}\n";
}
foreach ($d['details']['offers'] ?? [] as $o) {
    echo "{$o['seller']}: {$o['price']} {$d['currency']}\n";
}

$both = $api->product($url);
if ($both['price'] === null) {
    echo 'Цены нет: ', $both['price_error']['code'], "\n";
}
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы. Каждая ссылка со статусом ok тратит 1 запрос (2 с применённым
городом) — `cost` и `warnings` у каждой ссылки свои.

```php
foreach ($api->prices(['https://...', 'https://...']) as $item) {
    echo $item['url'], ': ', $item['status'] === 'ok' ? $item['price'] : $item['error']['code'], "\n";
}
```

Если таймаут истёк, а часть страниц ещё грузится, клиент бросает `PendingTimeoutException`.
Готовые ссылки лежат в `getPartialResults()`.

## Поиск, категории, лимит

```php
$found = $api->search('wildberries.ru', 'ноутбук', ['page' => 1]);
$category = $api->category('https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/');
echo $api->account()['requests_left'];
$sites = $api->sites();
```

Поиск и категория тратят 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (`cost`).
Если запрос — название бренда и магазин (dns-shop.ru) показал страницу бренда вместо поиска, в `warnings` —
предупреждение `Warning::BRAND_PAGE`: в `items` — те немногие товары, что на этой странице, а в `links`
предупреждения — ссылки на категории бренда (их товары — через `category()`).

Город: `$api->price($url, ['city' => 'spb'])`. Работает только на сайтах из `city_sites` ответа `sites()`;
на остальных ответ — без города, с предупреждением в `warnings`. Цена для города, отличного от города сайта
по умолчанию, стоит 2 запроса. На urltoprice.com городов нет.

## Настройки

`new Client($key, [...])`:

- `base_url`: по умолчанию `https://priceapi.ru`, `https://urltoprice.com` — международный сайт;
- `timeout`: общее время на вызов в секундах, 300;
- `wait`: сколько секунд сервер держит один запрос (0..120), 60;
- `retry_delay`: пауза, если API не сказал, сколько ждать, 5;
- `transport`: своя функция HTTP (прокси, Guzzle, тесты).

## Тесты

```
php tests/run.php
```

Тесты работают на подменённом HTTP, к priceapi.ru не обращаются.
