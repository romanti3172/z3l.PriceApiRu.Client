<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/**
 * Клиент PriceAPI (priceapi.ru): цена, наличие и описание товара по ссылке на его страницу.
 *
 * Каждый метод сам дожидается загрузки страницы: если API ответил 202 (status "pending"), клиент
 * спит retry_after секунд и повторяет тот же запрос, пока не придёт готовый ответ или не истечёт
 * общий таймаут. Превышение лимита в минуту (429 rate_limited), ответы 5xx и сетевые сбои тоже
 * повторяются с паузой; остальные ошибки сразу бросаются как PriceApiException.
 *
 * Ответы — JSON API в виде ассоциативных массивов; поля описаны в https://priceapi.ru/docs
 * (price, old_price, currency, stock, title, seller, source, city, cost, warnings, checked_at; details — у
 * /v1/details и /v1/product). Значения stock — константы класса Stock.
 *
 * cost — сколько запросов лимита занял ответ: цена 1, или 2, если применён город (сайт цену по городу знает и это не
 * его город по умолчанию); описание 1; цена с описанием — цена плюс 1 за описание; поиск и категория — 1 за каждые
 * 10 товаров, вдвое больше с городом; 0 — ответ лимит не тратит. warnings — предупреждения (коды — константы класса
 * Warning), есть только когда нужны: например, город к этому сайту не применить. Это не ошибка, а обычный ответ.
 *
 * Город (опция city): работает только на сайтах из city_sites ответа sites(); на остальных ответ — без города,
 * с предупреждением в warnings. На urltoprice.com городов нет.
 */
final class Client
{
    /** Сколько ссылок API принимает в одном запросе /v1/prices; длинные списки отправляются частями. */
    public const MAX_BATCH = 100;

    /** Ключ API. */
    private string $apiKey;
    /** Адрес API без косой черты в конце. */
    private string $baseUrl;
    /** @var callable(string, string, array<string,string>, ?string, int): array{0:int,1:array<string,string>,2:string} */
    private $transport;
    /** @var callable(float): void */
    private $sleep;
    /** @var callable(): float */
    private $clock;

    /**
     * Создаёт клиент.
     *
     * @param string $apiKey ключ из кабинета https://priceapi.ru/cabinet/keys (pa_...)
     * @param array{base_url?:string, timeout?:float, wait?:int, retry_delay?:float, transport?:callable, sleep?:callable, clock?:callable} $options
     *   base_url: https://priceapi.ru или https://urltoprice.com для международного сайта;
     *   timeout: сколько всего секунд длится один вызов, с ожиданием загрузки и повторами (300);
     *   wait: сколько секунд сервер держит один запрос, ожидая страницу, 0..120 (60);
     *   retry_delay: пауза перед повтором, если API не сказал, сколько ждать (5);
     *   transport: замена HTTP-слоя: fn(метод, адрес, заголовки, тело, таймаут) => [код, заголовки, тело],
     *   при сетевом сбое бросает TransportException;
     *   sleep, clock: пауза и часы, подменяются в тестах.
     */
    public function __construct(string $apiKey, private array $options = [])
    {
        $apiKey = trim($apiKey);
        if ($apiKey === '') {
            throw new \InvalidArgumentException('Нужен ключ API');
        }
        $this->apiKey = $apiKey;
        $this->baseUrl = rtrim($options['base_url'] ?? 'https://priceapi.ru', '/');
        $this->transport = $options['transport'] ?? [self::class, 'curlTransport'];
        $this->sleep = $options['sleep'] ?? static function (float $s): void { usleep((int) round($s * 1e6)); };
        $this->clock = $options['clock'] ?? static fn (): float => microtime(true);
    }

    /**
     * Цена, наличие, название и продавец товара по ссылке на его страницу (POST /v1/price). Тратит 1 запрос,
     * или 2 за цену с применённым городом; сколько потрачено — в cost.
     * Если страница загрузилась, а цены на ней нет («цена по запросу»), это обычный ответ: price = null, price_error
     * (code, message, page_title) говорит почему, остальные поля — что нашлось на странице; лимит он не тратит.
     *
     * @param string $url ссылка на страницу товара
     * @param array{max_age?:int, city?:string, timeout?:float} $options max_age, ключ города, таймаут вызова
     * @return array{url:string, price:?float, old_price:?float, currency:?string, stock:string, title:?string, seller:?string, source:?string, price_error?:?array{code:string, message:?string, page_title?:?string}, city?:?string, cost:int, warnings?:list<array{code:string, message:?string, links?:?list<string>}>, checked_at:string}
     *   stock — одно из констант Stock: in_stock, on_order, in_transit, offline_only, reserved, out_of_stock, unknown;
     *   cost — 1, 2 с применённым городом, 0 у ответа без цены
     * @throws PageException 422: страница не загрузилась или это не страница товара (not_loaded, invalid_page, not_found...)
     * @throws PendingTimeoutException страница ещё грузилась, когда истёк таймаут
     * @throws PriceApiException любая другая ошибка
     */
    public function price(string $url, array $options = []): array
    {
        return $this->productPage('/v1/price', $url, $options);
    }

    /**
     * Описание товара по ссылке (POST /v1/details): фото, текст, бренд, артикулы, категории, характеристики,
     * таблицы размеров, размеры и цвета с ценой и наличием (variants), предложения других продавцов (offers).
     * Та же загрузка страницы, что и для цены: после price() той же ссылки ответ приходит сразу. Тратит 1 запрос (cost).
     *
     * @param string $url ссылка на страницу товара
     * @param array{max_age?:int, city?:string, timeout?:float} $options max_age, ключ города, таймаут вызова
     * @return array{url:string, title:?string, seller:?string, currency:?string, details:?array{image:?string, images:?list<string>, description:?string, brand:?string, mpn:?string, sku:?string, rating:?float, reviews:?int, categories:?list<string>, specs:?list<array{name:string, value:string, key?:?string, number?:?float, code?:?string}>, tables:?list<array{title:?string, columns:list<string>, rows:list<list<string>>}>, variants:?list<array{url:?string, color:?string, size:?string, size_alt:?string, current:bool, price:?float, old_price:?float, stock:string, quantity:?int, image:?string, specs?:?list<array{name:string, value:string, key?:?string, number?:?float, code?:?string}>}>, offers:?list<array{url:?string, seller:?string, current:bool, price:?float, old_price:?float, stock:string, quantity:?int}>}, details_error?:?array{code:string, message:?string, page_title?:?string}, city?:?string, cost:int, warnings?:list<array{code:string, message:?string, links?:?list<string>}>, checked_at:string}
     *   цены размеров и предложений — в валюте currency; у характеристик недвижимости и авто — постоянный key
     *   (area, rooms, year, mileage...) и значение числом (number: 64.3 для «64,3 м²») или кодом (code: at для
     *   «автоматическая»); страница загрузилась, а описания нет — обычный ответ: details_error говорит почему
     *   (no_details), в details — то немногое, что нашлось (категории, артикул), или null; лимит не тратит, cost = 0
     * @throws PageException 422: страница не загрузилась или это не страница товара
     * @throws PendingTimeoutException страница ещё грузилась, когда истёк таймаут
     * @throws PriceApiException любая другая ошибка
     */
    public function details(string $url, array $options = []): array
    {
        return $this->productPage('/v1/details', $url, $options);
    }

    /**
     * Цена и описание товара одним ответом (POST /v1/product): поля price() и details(). Тратит запросы цены
     * (1, или 2 с применённым городом) и 1 за описание, каждое — только если оно есть; сколько потрачено — в cost. Если цены нет, а описание есть, price = null, а price_error
     * (code, message) говорит почему.
     *
     * @param string $url ссылка на страницу товара
     * @param array{max_age?:int, city?:string, timeout?:float} $options max_age, ключ города, таймаут вызова
     * @return array{url:string, price:?float, old_price:?float, currency:?string, stock:string, title:?string, seller:?string, source:?string, details:?array<string,mixed>, price_error:?array{code:string, message:?string}, city?:?string, cost:int, warnings?:list<array{code:string, message:?string, links?:?list<string>}>, checked_at:string}
     *   без описания в details — то немногое, что нашлось, или null; нет ни цены, ни описания — тоже обычный ответ:
     *   price null, price_error говорит почему; лимит не тратит, cost = 0
     * @throws PageException 422: страница не загрузилась или это не страница товара
     * @throws PendingTimeoutException страница ещё грузилась, когда истёк таймаут
     * @throws PriceApiException любая другая ошибка
     */
    public function product(string $url, array $options = []): array
    {
        return $this->productPage('/v1/product', $url, $options);
    }

    /**
     * Один запрос по ссылке на товар: /v1/price, /v1/details или /v1/product.
     *
     * @param array{max_age?:int, city?:string, timeout?:float} $options
     * @return array<string,mixed>
     */
    private function productPage(string $path, string $url, array $options): array
    {
        if ($url === '') {
            throw new \InvalidArgumentException('Нужна ссылка');
        }
        $data = $this->send('POST', $path, fn (int $wait) => [
            'url' => $url, 'max_age' => $options['max_age'] ?? null, 'wait' => $wait, 'city' => $options['city'] ?? null,
        ], $this->deadline($options['timeout'] ?? null));
        // страница загрузилась без цены (или описания): приходит 422 с тем, что нашлось, — это ответ, причина
        // в price_error (у описания — в details_error); такой ответ лимит не тратит
        if (is_array($data['error'] ?? null)) {
            if ($path === '/v1/details') {
                $data['details_error'] = $data['error'];
            } elseif (($data['price_error'] ?? null) === null) {
                $data['price_error'] = $data['error'];
            }
            unset($data['error']);
        }
        $data['cost'] ??= 0;
        return $data;
    }

    /**
     * Цены по многим ссылкам (POST /v1/prices, частями по 100). Ждёт, пока не останется ссылок в статусе
     * pending, повторяя запрос только для них. Каждая ссылка возвращается один раз, со статусом ok или error,
     * в порядке запроса ("url" — нормализованная ссылка). Ссылка со статусом ok — поля price() с cost
     * (1, или 2 с применённым городом) и warnings, если они есть; у ссылки с ошибкой — error и нет cost.
     *
     * @param string[] $urls ссылки на страницы товаров
     * @param array{max_age?:int, city?:string, timeout?:float} $options max_age, ключ города, таймаут вызова
     * @return list<array{url:string, status:string, price?:?float, old_price?:?float, currency?:?string, stock?:string, title?:?string, seller?:?string, source?:?string, city?:?string, cost?:int, warnings?:list<array{code:string, message:?string, links?:?list<string>}>, error?:array{code:string, message:?string, page_title?:?string}, checked_at?:string}>
     * @throws PendingTimeoutException часть страниц ещё грузилась; готовые ссылки — в getPartialResults()
     */
    public function prices(array $urls, array $options = []): array
    {
        $given = array_values(array_filter($urls, static fn ($u) => is_string($u) && $u !== ''));
        $deadline = $this->deadline($options['timeout'] ?? null);
        $result = [];
        foreach (array_chunk($given, self::MAX_BATCH) as $pending) {
            $order = null;
            while (true) {
                $send = $pending;
                $data = $this->send('POST', '/v1/prices', fn (int $wait) => [
                    'urls' => $send, 'max_age' => $options['max_age'] ?? null, 'wait' => $wait, 'city' => $options['city'] ?? null,
                ], $deadline);
                $items = $data['results'] ?? [];
                if ($order === null) {
                    $order = $items;
                } else {
                    // подставляем готовые ответы на место ссылок, которые ждали
                    $done = [];
                    foreach ($items as $item) {
                        $done[$item['url']] ??= $item;
                    }
                    foreach ($order as $i => $item) {
                        if (($item['status'] ?? '') === 'pending' && isset($done[$item['url']])) {
                            $order[$i] = $done[$item['url']];
                        }
                    }
                }
                $pending = array_values(array_unique(array_column(
                    array_filter($order, static fn ($x) => ($x['status'] ?? '') === 'pending'), 'url')));
                if ($pending === []) {
                    break;
                }
                $pause = !empty($data['retry_after']) ? (float) $data['retry_after'] : $this->retryDelay();
                if (!$this->pause($pause, $deadline)) {
                    foreach ($order as $item) {
                        if (($item['status'] ?? '') !== 'pending') {
                            $result[] = $item;
                        }
                    }
                    throw new PendingTimeoutException(
                        sprintf('PriceAPI: страниц ещё загружалось, когда истёк таймаут: %d', count($pending)), $result);
                }
            }
            array_push($result, ...$order);
        }
        return $result;
    }

    /**
     * Страница результатов поиска магазина (POST /v1/search). Тратит 1 запрос за каждые 10 товаров страницы,
     * вдвое больше с применённым городом (cost).
     *
     * @param string $site домен магазина, например wildberries.ru
     * @param string $query что искать
     * @param array{page?:int, city?:string, max_age?:int, timeout?:float} $options страница, город, max_age, таймаут
     * @return array<string,mixed> site, query, page, city, total, items, cost, warnings (если есть), checked_at;
     *   запрос — название бренда, и магазин (dns-shop.ru) показал страницу бренда вместо поиска — предупреждение
     *   Warning::BRAND_PAGE: items — те немногие товары, что на этой странице, а links предупреждения — ссылки на
     *   категории бренда (спросите их через category())
     */
    public function search(string $site, string $query, array $options = []): array
    {
        if ($site === '' || $query === '') {
            throw new \InvalidArgumentException('Нужны сайт и текст запроса');
        }
        return $this->send('POST', '/v1/search', fn (int $wait) => [
            'site' => $site, 'query' => $query, 'page' => $options['page'] ?? null, 'city' => $options['city'] ?? null,
            'max_age' => $options['max_age'] ?? null, 'wait' => $wait,
        ], $this->deadline($options['timeout'] ?? null));
    }

    /**
     * Страница товаров категории магазина по её ссылке (POST /v1/category). Тратит 1 запрос за каждые 10 товаров
     * страницы, вдвое больше с применённым городом (cost).
     *
     * @param string $url ссылка на категорию, как в браузере
     * @param array{page?:int, city?:string, max_age?:int, timeout?:float} $options страница, город, max_age, таймаут
     * @return array<string,mixed> site, url, page, city, total, items, cost, warnings (если есть), checked_at
     */
    public function category(string $url, array $options = []): array
    {
        if ($url === '') {
            throw new \InvalidArgumentException('Нужна ссылка');
        }
        return $this->send('POST', '/v1/category', fn (int $wait) => [
            'url' => $url, 'page' => $options['page'] ?? null, 'city' => $options['city'] ?? null,
            'max_age' => $options['max_age'] ?? null, 'wait' => $wait,
        ], $this->deadline($options['timeout'] ?? null));
    }

    /** Сайты, где работают поиск и категории, и ключи городов (GET /v1/sites). Не тратит лимит. */
    public function sites(): array
    {
        return $this->send('GET', '/v1/sites', null, $this->deadline(null));
    }

    /** Тариф и сколько ответов осталось в этом месяце (GET /v1/account). Не тратит лимит. */
    public function account(): array
    {
        return $this->send('GET', '/v1/account', null, $this->deadline(null));
    }

    /** Текущее время по часам клиента, секунды. */
    private function now(): float
    {
        return (float) ($this->clock)();
    }

    /** Момент, после которого ждать больше нельзя. */
    private function deadline(?float $timeout): float
    {
        return $this->now() + ($timeout ?? (float) ($this->options['timeout'] ?? 300));
    }

    /** Пауза перед повтором, если API не сказал, сколько ждать. */
    private function retryDelay(): float
    {
        return (float) ($this->options['retry_delay'] ?? 5);
    }

    /** Растущая пауза после сбоя: 5, 10, 20, 30 секунд. */
    private function backoff(int $failures): float
    {
        return min(30.0, $this->retryDelay() * 2 ** min($failures - 1, 5));
    }

    /** Спит, если пауза не выйдет за срок; иначе возвращает false. */
    private function pause(float $seconds, float $deadline): bool
    {
        $seconds = max(0.0, $seconds);
        if ($this->now() + $seconds >= $deadline) {
            return false;
        }
        ($this->sleep)($seconds);
        return true;
    }

    /**
     * Один вызов API со всем ожиданием: 202 — пауза retry_after и тот же запрос; 429 rate_limited, 5xx
     * и сетевой сбой — пауза и повтор; 200 — разобранный JSON; всё остальное — исключение.
     *
     * @return array<string,mixed>
     */
    private function send(string $method, string $path, ?callable $makeBody, float $deadline): array
    {
        $failures = 0;
        while (true) {
            $left = $deadline - $this->now();
            if ($left <= 0) {
                throw new PendingTimeoutException('PriceAPI: истёк таймаут');
            }
            $wait = max(0, min((int) ($this->options['wait'] ?? 60), 120, (int) floor($left)));
            $headers = [
                'Authorization' => 'Bearer ' . $this->apiKey,
                'Accept' => 'application/json',
                'User-Agent' => 'z3l-priceapiru-client-php',
            ];
            $body = null;
            if ($makeBody !== null) {
                $body = json_encode(array_filter($makeBody($wait), static fn ($v) => $v !== null),
                    JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_THROW_ON_ERROR);
                $headers['Content-Type'] = 'application/json; charset=utf-8';
            }

            try {
                [$status, $responseHeaders, $text] = ($this->transport)($method, $this->baseUrl . $path, $headers, $body, $wait + 30);
            } catch (TransportException $e) {
                // сетевой сбой или зависшее соединение: повтор с растущей паузой
                $failures++;
                if (!$this->pause($this->backoff($failures), $deadline)) {
                    throw new PendingTimeoutException('PriceAPI: нет ответа до истечения таймаута: ' . $e->getMessage(), null, $e);
                }
                continue;
            }

            $data = json_decode($text, true);
            if ($status === 200) {
                if (!is_array($data)) {
                    throw new PriceApiException(200, 'invalid_answer', 'PriceAPI: ответ — не JSON: ' . self::short($text));
                }
                return $data;
            }

            $data = is_array($data) ? $data : [];
            // 422 о странице товара, которая загрузилась без цены или описания (в ответе есть title): это ответ
            if ($status === 422 && in_array($path, self::PRODUCT_PATHS, true) && array_key_exists('title', $data)) {
                return $data;
            }
            $error = is_array($data['error'] ?? null) ? $data['error'] : [];
            $retryAfter = null;
            if (is_int($data['retry_after'] ?? null) || is_float($data['retry_after'] ?? null)) {
                $retryAfter = (float) $data['retry_after'];
            } elseif (is_numeric($responseHeaders['retry-after'] ?? null)) {
                $retryAfter = (float) $responseHeaders['retry-after'];
            }

            if ($status === 202) {
                // страница ещё грузится: ждём, сколько сказал API, и повторяем тот же запрос
                if (!$this->pause($retryAfter ?? $this->retryDelay(), $deadline)) {
                    throw new PendingTimeoutException('PriceAPI: страница ещё загружалась, когда истёк таймаут');
                }
                continue;
            }

            if (($status === 429 && ($error['code'] ?? '') === 'rate_limited') || $status >= 500) {
                // лимит в минуту или временная ошибка сервера: пауза и повтор
                $failures++;
                $pause = $retryAfter ?? ($status === 429 ? 10.0 : $this->backoff($failures));
                if (!$this->pause($pause, $deadline)) {
                    throw self::error($status, $error, $data, $text, $path);
                }
                continue;
            }

            throw self::error($status, $error, $data, $text, $path);
        }
    }

    /** Пути запросов по ссылке на товар. */
    private const PRODUCT_PATHS = ['/v1/price', '/v1/details', '/v1/product'];

    /** Исключение по ответу с ошибкой; для 422 товара — с заголовком загруженной страницы. */
    private static function error(int $status, array $error, array $data, string $text, string $path): PriceApiException
    {
        $code = (string) (($error['code'] ?? '') !== '' ? $error['code'] : 'http_' . $status);
        $message = sprintf('PriceAPI %d %s: %s', $status, $code, $error['message'] ?? self::short($text));
        if ($status === 422 && in_array($path, self::PRODUCT_PATHS, true)) {
            return new PageException($code, $message, $error['page_title'] ?? null, $data);
        }
        return new PriceApiException($status, $code, $message, $data);
    }

    /** Начало длинного ответа для сообщения об ошибке. */
    private static function short(string $text): string
    {
        return mb_strlen($text) > 300 ? mb_substr($text, 0, 300) . '...' : $text;
    }

    /**
     * HTTP-запрос через ext-curl: транспорт по умолчанию. Ответы 4xx/5xx возвращает, а не бросает;
     * при сетевом сбое бросает TransportException.
     *
     * @param array<string,string> $headers
     * @return array{0:int,1:array<string,string>,2:string}
     */
    public static function curlTransport(string $method, string $url, array $headers, ?string $body, int $timeout): array
    {
        $responseHeaders = [];
        $ch = curl_init($url);
        $lines = [];
        foreach ($headers as $name => $value) {
            $lines[] = $name . ': ' . $value;
        }
        curl_setopt_array($ch, [
            CURLOPT_CUSTOMREQUEST => $method,
            CURLOPT_HTTPHEADER => $lines,
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_CONNECTTIMEOUT => 30,
            CURLOPT_TIMEOUT => $timeout,
            CURLOPT_HEADERFUNCTION => static function ($ch, string $line) use (&$responseHeaders): int {
                $parts = explode(':', $line, 2);
                if (count($parts) === 2) {
                    $responseHeaders[strtolower(trim($parts[0]))] = trim($parts[1]);
                }
                return strlen($line);
            },
        ]);
        if ($body !== null) {
            curl_setopt($ch, CURLOPT_POSTFIELDS, $body);
        }
        $text = curl_exec($ch);
        if ($text === false) {
            $message = curl_error($ch);
            throw new TransportException($message !== '' ? $message : 'network failure');
        }
        $status = (int) curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
        return [$status, $responseHeaders, (string) $text];
    }
}
