<?php

// Тесты на подменённом HTTP: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.
// Запуск из папки php: php tests/run.php (пакеты не нужны)

declare(strict_types=1);

require __DIR__ . '/../src/Exceptions.php';
require __DIR__ . '/../src/Client.php';
require __DIR__ . '/../src/Stock.php';
require __DIR__ . '/../src/Warning.php';

use Z3l\PriceApiRu\Client;
use Z3l\PriceApiRu\PageException;
use Z3l\PriceApiRu\Stock;
use Z3l\PriceApiRu\PendingTimeoutException;
use Z3l\PriceApiRu\PriceApiException;
use Z3l\PriceApiRu\TransportException;
use Z3l\PriceApiRu\Warning;

const URL = 'https://shop.example.ru/product/1';
const PRICE = [
    'url' => URL, 'price' => 12990.0, 'old_price' => 15990, 'currency' => 'RUB', 'stock' => 'in_stock',
    'title' => 'Phone', 'seller' => 'Acme Store',
    'source' => 'jsonld', 'city' => null, 'checked_at' => '2026-10-31T20:15:04Z',
];

/** Поддельный HTTP: очередь ответов, записанные запросы, поддельные часы. */
final class Fake
{
    public array $answers = [];
    public array $requests = [];
    public array $pauses = [];
    public float $now = 0;

    /** Добавляет ответ в очередь; код 0 — сетевой сбой. */
    public function add(int $status, mixed $body, ?int $retryAfter = null): void
    {
        $this->answers[] = [$status, $body, $retryAfter];
    }

    /** Клиент, который ходит в поддельный HTTP. */
    public function client(float $timeout = 300): Client
    {
        return new Client('pa_test', [
            'timeout' => $timeout,
            'transport' => function (string $method, string $url, array $headers, ?string $body, int $timeout): array {
                $this->requests[] = [$method, $url, $headers, $body === null ? null : json_decode($body, true)];
                [$status, $answer, $retryAfter] = array_shift($this->answers) ?? throw new RuntimeException('поддельные ответы кончились');
                if ($status === 0) {
                    throw new TransportException('connection reset');
                }
                return [$status, $retryAfter === null ? [] : ['retry-after' => (string) $retryAfter], json_encode($answer)];
            },
            'sleep' => function (float $s): void { $this->pauses[] = $s; $this->now += $s; },
            'clock' => fn (): float => $this->now,
        ]);
    }
}

/** Проверка: бросает исключение, если условие ложно. */
function check(bool $ok, string $what): void
{
    if (!$ok) {
        throw new RuntimeException('не прошло: ' . $what);
    }
}

/** Вызывает функцию и возвращает брошенное ей исключение. */
function thrown(callable $call): Throwable
{
    try {
        $call();
    } catch (Throwable $e) {
        return $e;
    }
    throw new RuntimeException('не прошло: исключения не было');
}

$tests = [
    'цена: ждёт pending и повторяет тот же запрос' => function () {
        $f = new Fake();
        $f->add(202, ['url' => URL, 'status' => 'pending', 'retry_after' => 7], 7);
        $f->add(202, ['url' => URL, 'status' => 'pending', 'retry_after' => 3], 3);
        $f->add(200, PRICE);

        $price = $f->client()->price(URL, ['city' => 'spb']);

        check($price['price'] == 12990 && $price['old_price'] == 15990 && $price['stock'] === 'in_stock', 'fields');
        check($price['seller'] === 'Acme Store' && !array_key_exists('details', $price), 'seller');
        check($f->pauses == [7, 3], 'pauses');
        check(count($f->requests) === 3, 'three requests');
        foreach ($f->requests as [$method, $url, $headers, $body]) {
            check($method === 'POST' && str_ends_with($url, '/v1/price'), 'POST /v1/price');
            check($headers['Authorization'] === 'Bearer pa_test', 'key');
            check($body === ['url' => URL, 'wait' => 60, 'city' => 'spb'], 'the same body');
        }
    },
    'pending дольше таймаута — ошибка timeout' => function () {
        $f = new Fake();
        for ($i = 0; $i < 10; $i++) {
            $f->add(202, ['status' => 'pending', 'retry_after' => 10], 10);
        }
        $e = thrown(fn () => $f->client(25)->price(URL));
        check($e instanceof PendingTimeoutException && $e->getErrorCode() === 'timeout', 'timeout');
        check(count($f->requests) === 3, 'three requests');
    },
    'нет цены — обычный ответ: price null, причина в price_error' => function () {
        $f = new Fake();
        $f->add(422, ['url' => URL, 'price' => null, 'stock' => 'in_stock', 'title' => 'Price on request',
            'seller' => null, 'error' => ['code' => 'no_price', 'message' => 'No price', 'page_title' => 'Price on request']]);
        $p = $f->client()->price(URL);
        check($p['price'] === null && $p['price_error']['code'] === 'no_price' && $p['price_error']['page_title'] === 'Price on request', 'price_error');
        check($p['title'] === 'Price on request' && $p['stock'] === Stock::IN_STOCK && !array_key_exists('error', $p), 'fields');
        check(count($f->requests) === 1, 'one request');
    },
    'наличие reserved: единственный экземпляр зарезервирован' => function () {
        $f = new Fake();
        $f->add(200, ['stock' => 'reserved'] + PRICE);
        check($f->client()->price(URL)['stock'] === Stock::RESERVED, 'reserved');
    },
    'страница не загрузилась — PageException с заголовком страницы' => function () {
        $f = new Fake();
        $f->add(422, ['url' => URL, 'error' => ['code' => 'invalid_page', 'message' => 'Bot protection', 'page_title' => 'Just a moment...']]);
        $e = thrown(fn () => $f->client()->price(URL));
        check($e instanceof PageException && $e->getStatus() === 422 && $e->getErrorCode() === 'invalid_page', 'PageException');
        check($e->getPageTitle() === 'Just a moment...', 'page_title');
    },
    'описание: размеры, предложения, таблицы; POST /v1/details' => function () {
        $f = new Fake();
        $f->add(200, ['url' => URL, 'title' => 'Dress', 'seller' => 'Shop', 'currency' => 'RUB',
            'details' => ['image' => 'https://i/1.jpg', 'brand' => 'Acme', 'sku' => 'A1', 'rating' => 4.7, 'reviews' => 55, 'categories' => ['Women', 'Dresses'],
                'specs' => [['name' => 'Material', 'value' => 'Cotton']],
                'tables' => [['title' => 'Sizes', 'columns' => ['RU', 'INT'], 'rows' => [['48', 'M']]]],
                'variants' => [['url' => null, 'color' => 'Red', 'size' => '48', 'size_alt' => 'M', 'current' => true,
                    'price' => 1990, 'old_price' => 2990, 'stock' => 'offline_only', 'quantity' => 3, 'image' => null,
                    'specs' => [['name' => 'Масса, кг', 'value' => '8.7']]]],
                'offers' => [['url' => URL . '?seller=2', 'seller' => 'Other', 'current' => false, 'price' => 2100,
                    'old_price' => null, 'stock' => 'in_stock', 'quantity' => null]]],
            'city' => 'moscow', 'checked_at' => '2026-12-20T10:00:00Z']);
        $d = $f->client()->details(URL);
        check(count($f->requests) === 1 && str_ends_with($f->requests[0][1], '/v1/details'), 'POST /v1/details');
        check($d['title'] === 'Dress' && $d['seller'] === 'Shop' && $d['details']['brand'] === 'Acme', 'fields');
        check($d['details']['tables'][0]['rows'][0][1] === 'M', 'tables');
        check($d['details']['rating'] == 4.7 && $d['details']['reviews'] === 55, 'rating');
        $v = $d['details']['variants'][0];
        check($v['current'] === true && $v['size_alt'] === 'M' && $v['price'] == 1990 && $v['stock'] === Stock::OFFLINE_ONLY && $v['quantity'] === 3 && $v['specs'][0]['value'] === '8.7', 'variant');
        $o = $d['details']['offers'][0];
        check($o['seller'] === 'Other' && $o['current'] === false && $o['price'] == 2100, 'offer');
    },
    'нет описания — обычный ответ с details = null' => function () {
        $f = new Fake();
        $f->add(422, ['url' => URL, 'currency' => 'RUB', 'title' => 'Phone', 'seller' => null, 'details' => null,
            'error' => ['code' => 'no_details', 'message' => 'No description']]);
        $d = $f->client()->details(URL);
        check($d['title'] === 'Phone' && $d['details'] === null && !array_key_exists('error', $d), 'details null');
        check($d['details_error']['code'] === 'no_details' && $d['cost'] === 0 && !array_key_exists('price_error', $d), 'details_error');
    },
    'без описания страница может нести немногое найденное: категории, артикул' => function () {
        $f = new Fake();
        $f->add(422, ['url' => URL, 'currency' => null, 'title' => 'Phone', 'seller' => null,
            'details' => ['image' => null, 'sku' => 'A-1', 'categories' => ['Phones'], 'specs' => null],
            'error' => ['code' => 'no_details', 'message' => 'No description']]);
        $d = $f->client()->details(URL);
        check($d['details']['categories'] === ['Phones'] && $d['details']['sku'] === 'A-1', 'found');
        check($d['details_error']['code'] === 'no_details', 'details_error');
    },
    'цена с городом: cost 2; город, которого у сайта нет, — предупреждение' => function () {
        $f = new Fake();
        $f->add(200, ['url' => URL, 'price' => 100, 'currency' => 'RUB', 'stock' => 'in_stock', 'title' => 'Phone',
            'source' => 'site', 'city' => 'spb', 'cost' => 2]);
        $f->add(200, ['url' => URL, 'price' => 100, 'currency' => 'RUB', 'stock' => 'in_stock', 'title' => 'Phone',
            'source' => 'site', 'city' => null, 'cost' => 1,
            'warnings' => [['code' => 'city_not_supported', 'message' => 'The city parameter is not supported for shop.example.ru']]]);
        $spb = $f->client()->price(URL, ['city' => 'spb']);
        $other = $f->client()->price(URL, ['city' => 'spb']);
        check($spb['cost'] === 2 && !array_key_exists('warnings', $spb), 'cost 2');
        check($other['cost'] === 1 && $other['warnings'][0]['code'] === Warning::CITY_NOT_SUPPORTED, 'warning');
    },
    'характеристики с постоянным ключом: число или код' => function () {
        $f = new Fake();
        $f->add(200, ['url' => URL, 'currency' => 'RUB', 'title' => 'Car', 'seller' => null, 'details' => ['specs' => [
            ['name' => 'Пробег', 'value' => '64 300 км', 'key' => 'mileage', 'number' => 64300],
            ['name' => 'Коробка', 'value' => 'автоматическая', 'key' => 'transmission', 'code' => 'at'],
            ['name' => 'Цвет', 'value' => 'белый'],
        ]], 'city' => null, 'cost' => 1]);
        $d = $f->client()->details(URL);
        $specs = $d['details']['specs'];
        check($specs[0]['key'] === 'mileage' && $specs[0]['number'] == 64300, 'number');
        check($specs[1]['key'] === 'transmission' && $specs[1]['code'] === 'at', 'code');
        check(($specs[2]['key'] ?? null) === null && !array_key_exists('details_error', $d) && $d['cost'] === 1, 'plain');
    },
    'ни цены, ни описания — обычный ответ product() с price_error' => function () {
        $f = new Fake();
        $f->add(422, ['url' => URL, 'price' => null, 'currency' => null, 'stock' => 'on_order', 'title' => 'Fan', 'seller' => null,
            'details' => null, 'error' => ['code' => 'no_price', 'message' => 'Price on request']]);
        $p = $f->client()->product(URL);
        check($p['price'] === null && $p['details'] === null && $p['stock'] === Stock::ON_ORDER && $p['price_error']['code'] === 'no_price', 'answer');
    },
    'цена и описание: без цены price null и price_error' => function () {
        $f = new Fake();
        $f->add(200, ['url' => URL, 'price' => null, 'old_price' => null, 'currency' => null, 'stock' => 'unknown', 'title' => 'Machine',
            'seller' => null, 'details' => ['brand' => 'Acme', 'specs' => [['name' => 'Power', 'value' => '5 kW']]], 'source' => null,
            'price_error' => ['code' => 'no_price', 'message' => 'Price on request'], 'checked_at' => '2026-12-20T10:00:00Z']);
        $p = $f->client()->product(URL);
        check(str_ends_with($f->requests[0][1], '/v1/product'), 'POST /v1/product');
        check($p['price'] === null && $p['stock'] === Stock::UNKNOWN && $p['price_error']['code'] === 'no_price', 'price_error');
        check($p['details']['specs'][0]['value'] === '5 kW', 'details');
    },
    'цена и описание одним ответом' => function () {
        $f = new Fake();
        $f->add(200, ['url' => URL, 'price' => 12990, 'old_price' => null, 'currency' => 'RUB', 'stock' => 'in_transit', 'title' => 'Phone',
            'seller' => 'Shop', 'details' => ['brand' => 'Acme'], 'source' => 'site', 'price_error' => null]);
        $p = $f->client()->product(URL);
        check($p['price'] == 12990 && $p['stock'] === Stock::IN_TRANSIT && $p['seller'] === 'Shop', 'price');
        check($p['details']['brand'] === 'Acme' && $p['price_error'] === null, 'details');
    },
    'ошибки бросаются сразу, без повторов' => function () {
        foreach ([[401, 'invalid_key'], [402, 'no_subscription'], [400, 'invalid_url'], [429, 'quota_exceeded']] as [$status, $code]) {
            $f = new Fake();
            $f->add($status, ['error' => ['code' => $code, 'message' => 'm']]);
            $e = thrown(fn () => $f->client()->price(URL));
            check($e instanceof PriceApiException && !$e instanceof PageException, "$code type");
            check($e->getStatus() === $status && $e->getErrorCode() === $code, "$code code");
            check(count($f->requests) === 1 && $f->pauses === [], "$code not retried");
        }
    },
    'лимит в минуту, ошибка сервера и сетевой сбой повторяются' => function () {
        $f = new Fake();
        $f->add(429, ['error' => ['code' => 'rate_limited', 'message' => 'm']], 4);
        $f->add(503, ['error' => ['code' => 'unavailable', 'message' => 'm']], 6);
        $f->add(0, null);
        $f->add(200, PRICE);
        $price = $f->client()->price(URL);
        check($price['price'] == 12990, 'price');
        check(count($f->requests) === 4, 'four requests');
        check(array_slice($f->pauses, 0, 2) == [4, 6], 'pauses');
    },
    'пакет: повторяются только ссылки в pending, порядок сохраняется' => function () {
        $f = new Fake();
        $f->add(200, ['results' => [
            ['url' => 'https://a.ru/1', 'status' => 'ok', 'price' => 100, 'cost' => 1, 'warnings' => [['code' => 'city_not_available', 'message' => 'm']]],
            ['url' => 'https://b.ru/2', 'status' => 'pending'],
            ['url' => 'https://c.ru/3', 'status' => 'error', 'error' => ['code' => 'not_loaded', 'message' => 'm']],
        ], 'pending' => 1, 'retry_after' => 10]);
        $f->add(200, ['results' => [['url' => 'https://b.ru/2', 'status' => 'ok', 'price' => 200]], 'pending' => 0, 'retry_after' => null]);

        $items = $f->client()->prices(['https://a.ru/1', 'https://b.ru/2', 'https://c.ru/3']);

        check(array_column($items, 'url') === ['https://a.ru/1', 'https://b.ru/2', 'https://c.ru/3'], 'order');
        check(array_column($items, 'status') === ['ok', 'ok', 'error'], 'statuses');
        check($items[1]['price'] == 200 && $items[2]['error']['code'] === 'not_loaded', 'items');
        check($items[0]['cost'] === 1 && $items[0]['warnings'][0]['code'] === Warning::CITY_NOT_AVAILABLE && !isset($items[2]['cost']), 'cost, warnings');
        check($f->pauses == [10], 'pause');
        check($f->requests[1][3]['urls'] === ['https://b.ru/2'], 'only pending repeated');
    },
    'пакет: при таймауте отдаются готовые ссылки' => function () {
        $f = new Fake();
        for ($i = 0; $i < 5; $i++) {
            $f->add(200, ['results' => [['url' => 'https://a.ru/1', 'status' => 'ok', 'price' => 1], ['url' => 'https://b.ru/2', 'status' => 'pending']],
                'pending' => 1, 'retry_after' => 10]);
        }
        $e = thrown(fn () => $f->client()->prices(['https://a.ru/1', 'https://b.ru/2'], ['timeout' => 15]));
        check($e instanceof PendingTimeoutException && array_column($e->getPartialResults(), 'url') === ['https://a.ru/1'], 'partial');
    },
    'пакет отправляется частями по 100' => function () {
        $f = new Fake();
        $urls = array_map(fn ($i) => "https://a.ru/$i", range(1, 150));
        foreach ([array_slice($urls, 0, 100), array_slice($urls, 100)] as $part) {
            $f->add(200, ['results' => array_map(fn ($u) => ['url' => $u, 'status' => 'ok', 'price' => 1], $part), 'pending' => 0]);
        }
        $items = $f->client()->prices($urls);
        check(array_column($items, 'url') === $urls && count($f->requests) === 2, 'two parts');
    },
    'поиск ждёт pending' => function () {
        $f = new Fake();
        $f->add(202, ['site' => 'wildberries.ru', 'query' => 'ноутбук', 'page' => 1, 'status' => 'pending', 'retry_after' => 5], 5);
        $f->add(200, ['site' => 'wildberries.ru', 'query' => 'ноутбук', 'page' => 1, 'total' => 1000, 'cost' => 2,
            'warnings' => [['code' => 'city_not_available', 'message' => 'm']],
            'items' => [['url' => 'https://www.wildberries.ru/catalog/1/detail.aspx', 'title' => 'Laptop', 'price' => 50000]]]);
        $result = $f->client()->search('wildberries.ru', 'ноутбук');
        check($result['total'] === 1000 && $result['items'][0]['price'] === 50000 && count($f->requests) === 2, 'search');
        check($f->requests[0][3]['query'] === 'ноутбук', 'utf-8 query');
        check($result['cost'] === 2 && $result['warnings'][0]['code'] === Warning::CITY_NOT_AVAILABLE, 'cost, warnings');
    },
    'поиск по названию бренда: предупреждение brand_page со ссылками на категории бренда' => function () {
        $f = new Fake();
        $f->add(200, ['site' => 'dns-shop.ru', 'query' => 'casio', 'page' => 1, 'total' => 3, 'cost' => 1,
            'warnings' => [['code' => 'brand_page', 'message' => 'm', 'links' => ['https://www.dns-shop.ru/catalog/x/y/?brand=casio']]],
            'items' => [['url' => 'https://www.dns-shop.ru/product/1/', 'title' => 'Watch', 'price' => 5000]]]);
        $w = $f->client()->search('dns-shop.ru', 'casio')['warnings'][0];
        check($w['code'] === Warning::BRAND_PAGE && $w['links'] === ['https://www.dns-shop.ru/catalog/x/y/?brand=casio'], 'brand_page links');
    },
    'ошибка категории — обычная PriceApiException' => function () {
        $f = new Fake();
        $f->add(422, ['site' => 'dns-shop.ru', 'url' => 'https://www.dns-shop.ru/catalog/x/', 'error' => ['code' => 'no_products', 'message' => 'm']]);
        $e = thrown(fn () => $f->client()->category('https://www.dns-shop.ru/catalog/x/'));
        check($e instanceof PriceApiException && !$e instanceof PageException && $e->getErrorCode() === 'no_products', 'category');
    },
    'аккаунт' => function () {
        $f = new Fake();
        $f->add(200, ['plan' => 'trial', 'active' => true, 'requests_left' => 990]);
        check($f->client()->account()['requests_left'] === 990 && $f->requests[0][0] === 'GET', 'account');
    },
];

$failed = 0;
foreach ($tests as $name => $test) {
    try {
        $test();
        echo "ok   $name\n";
    } catch (Throwable $e) {
        $failed++;
        echo "FAIL $name: {$e->getMessage()}\n";
    }
}
echo sprintf("тестов: %d, не прошло: %d\n", count($tests), $failed);
exit($failed === 0 ? 0 : 1);
