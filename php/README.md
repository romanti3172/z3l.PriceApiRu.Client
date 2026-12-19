# z3l/priceapiru-client — клиент PriceAPI для PHP

Цена, наличие, фото и характеристики товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
PHP 8.1+, нужны расширения curl и json.

## Установка

```
composer require z3l/priceapiru-client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо исключение. Ответы — ассоциативные массивы
с полями из [документации](https://priceapi.ru/docs).

```php
use Z3l\PriceApiRu\Client;
use Z3l\PriceApiRu\PageException;
use Z3l\PriceApiRu\PendingTimeoutException;
use Z3l\PriceApiRu\PriceApiException;

$api = new Client('pa_ваш_ключ', ['timeout' => 180]); // сколько всего ждать, с учётом догрузки страницы

try {
    $p = $api->price('https://www.wildberries.ru/catalog/1859943327/detail.aspx');
    echo "{$p['title']}: {$p['price']} {$p['currency']}, {$p['stock']}\n";
    echo 'Бренд: ', $p['details']['brand'] ?? '-', "\n";
} catch (PageException $e) {
    // страница не загрузилась (not_loaded...) или на ней нет цены (no_price): что нашлось — в getPartial()
    echo 'Нет цены: ', $e->getErrorCode(), ' ', $e->getPartial()['title'] ?? '', "\n";
} catch (PendingTimeoutException $e) {
    echo "Страница не успела загрузиться — повторите позже\n";
} catch (PriceApiException $e) {
    // getStatus() и getErrorCode(): 401 invalid_key, 402 no_subscription, 429 quota_exceeded...
    echo $e->getMessage(), "\n";
}
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы.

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

Город: `$api->price($url, ['city' => 'spb'])`.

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
