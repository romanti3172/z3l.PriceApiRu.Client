<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/**
 * Client of PriceAPI (priceapi.ru): price, stock and details of a product by its page URL.
 *
 * Every method waits for pages that are still loading (HTTP 202 / status "pending"): it sleeps
 * retry_after seconds and repeats the same request until the answer is ready or the overall
 * timeout runs out. Rate limits (429 rate_limited), 5xx and network failures are retried with a
 * pause too; any other error is thrown at once as PriceApiException.
 *
 * Answers are the API's JSON as associative arrays: see https://priceapi.ru/docs for the fields
 * (price, old_price, currency, in_stock, stock, title, details, source, city, checked_at, cached).
 */
final class Client
{
    /** The API takes up to 100 URLs in one /v1/prices request; longer lists are sent in parts. */
    public const MAX_BATCH = 100;

    private string $apiKey;
    private string $baseUrl;
    /** @var callable(string, string, array<string,string>, ?string, int): array{0:int,1:array<string,string>,2:string} */
    private $transport;
    /** @var callable(float): void */
    private $sleep;
    /** @var callable(): float */
    private $clock;

    /**
     * @param string $apiKey the key from https://priceapi.ru/cabinet/keys (pa_...)
     * @param array{base_url?:string, timeout?:float, wait?:int, retry_delay?:float, transport?:callable, sleep?:callable, clock?:callable} $options
     *   base_url: https://priceapi.ru, or https://urltoprice.com for the international site;
     *   timeout: overall seconds for one call, waiting for pending pages and retries included (300);
     *   wait: seconds the server holds one request waiting for the page, 0..120 (60);
     *   retry_delay: pause before a retry when the API does not say how long to wait (5);
     *   transport: replaces the HTTP layer: fn(method, url, headers, body, timeout) => [status, headers, body],
     *   throws TransportException on a network failure.
     */
    public function __construct(string $apiKey, private array $options = [])
    {
        $apiKey = trim($apiKey);
        if ($apiKey === '') {
            throw new \InvalidArgumentException('API key is required');
        }
        $this->apiKey = $apiKey;
        $this->baseUrl = rtrim($options['base_url'] ?? 'https://priceapi.ru', '/');
        $this->transport = $options['transport'] ?? [self::class, 'curlTransport'];
        $this->sleep = $options['sleep'] ?? static function (float $s): void { usleep((int) round($s * 1e6)); };
        $this->clock = $options['clock'] ?? static fn (): float => microtime(true);
    }

    /**
     * Price, stock and details by a product page URL (POST /v1/price).
     *
     * @param array{max_age?:int, city?:string, timeout?:float} $options
     * @return array<string,mixed> price, old_price, currency, in_stock, stock, title, details, source, city, checked_at, cached
     * @throws PageException 422: the page did not load or has no price (getPartial() has title, stock, details)
     * @throws PendingTimeoutException the page was still loading when the timeout ran out
     * @throws PriceApiException any other error
     */
    public function price(string $url, array $options = []): array
    {
        if ($url === '') {
            throw new \InvalidArgumentException('URL is required');
        }
        return $this->send('POST', '/v1/price', fn (int $wait) => [
            'url' => $url, 'max_age' => $options['max_age'] ?? null, 'wait' => $wait, 'city' => $options['city'] ?? null,
        ], $this->deadline($options['timeout'] ?? null));
    }

    /**
     * Prices of many URLs (POST /v1/prices, by 100). Waits until no URL is pending, repeating the request
     * only for the pending ones. Every URL comes back once, with status ok or error, in the order given
     * ("url" is the normalized URL).
     *
     * @param string[] $urls
     * @param array{max_age?:int, city?:string, timeout?:float} $options
     * @return list<array<string,mixed>>
     * @throws PendingTimeoutException some URLs were still loading; getPartialResults() has the finished ones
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
                        sprintf('PriceAPI: %d page(s) were still loading when the timeout ran out', count($pending)), $result);
                }
            }
            array_push($result, ...$order);
        }
        return $result;
    }

    /**
     * A page of a store's own search results (POST /v1/search).
     *
     * @param array{page?:int, city?:string, max_age?:int, timeout?:float} $options
     * @return array<string,mixed> site, query, page, city, total, items, cost, checked_at, cached
     */
    public function search(string $site, string $query, array $options = []): array
    {
        if ($site === '' || $query === '') {
            throw new \InvalidArgumentException('site and query are required');
        }
        return $this->send('POST', '/v1/search', fn (int $wait) => [
            'site' => $site, 'query' => $query, 'page' => $options['page'] ?? null, 'city' => $options['city'] ?? null,
            'max_age' => $options['max_age'] ?? null, 'wait' => $wait,
        ], $this->deadline($options['timeout'] ?? null));
    }

    /**
     * A page of the products of a store's category by its link (POST /v1/category).
     *
     * @param array{page?:int, city?:string, max_age?:int, timeout?:float} $options
     * @return array<string,mixed> site, url, page, city, total, items, cost, checked_at, cached
     */
    public function category(string $url, array $options = []): array
    {
        if ($url === '') {
            throw new \InvalidArgumentException('URL is required');
        }
        return $this->send('POST', '/v1/category', fn (int $wait) => [
            'url' => $url, 'page' => $options['page'] ?? null, 'city' => $options['city'] ?? null,
            'max_age' => $options['max_age'] ?? null, 'wait' => $wait,
        ], $this->deadline($options['timeout'] ?? null));
    }

    /** Sites of search and categories, city keys (GET /v1/sites). Free. */
    public function sites(): array
    {
        return $this->send('GET', '/v1/sites', null, $this->deadline(null));
    }

    /** The plan and the responses left this month (GET /v1/account). Free. */
    public function account(): array
    {
        return $this->send('GET', '/v1/account', null, $this->deadline(null));
    }

    private function now(): float
    {
        return (float) ($this->clock)();
    }

    private function deadline(?float $timeout): float
    {
        return $this->now() + ($timeout ?? (float) ($this->options['timeout'] ?? 300));
    }

    private function retryDelay(): float
    {
        return (float) ($this->options['retry_delay'] ?? 5);
    }

    private function backoff(int $failures): float
    {
        return min(30.0, $this->retryDelay() * 2 ** min($failures - 1, 5));
    }

    /** Sleeps unless the pause would go past the deadline; false then. */
    private function pause(float $seconds, float $deadline): bool
    {
        $seconds = max(0.0, $seconds);
        if ($this->now() + $seconds >= $deadline) {
            return false;
        }
        ($this->sleep)($seconds);
        return true;
    }

    /** @return array<string,mixed> */
    private function send(string $method, string $path, ?callable $makeBody, float $deadline): array
    {
        $failures = 0;
        while (true) {
            $left = $deadline - $this->now();
            if ($left <= 0) {
                throw new PendingTimeoutException('PriceAPI: the timeout ran out');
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
                // network failure or a hung connection: retry with a growing pause
                $failures++;
                if (!$this->pause($this->backoff($failures), $deadline)) {
                    throw new PendingTimeoutException('PriceAPI: no answer before the timeout: ' . $e->getMessage(), null, $e);
                }
                continue;
            }

            $data = json_decode($text, true);
            if ($status === 200) {
                if (!is_array($data)) {
                    throw new PriceApiException(200, 'invalid_answer', 'PriceAPI: the answer is not JSON: ' . self::short($text));
                }
                return $data;
            }

            $data = is_array($data) ? $data : [];
            $error = is_array($data['error'] ?? null) ? $data['error'] : [];
            $retryAfter = null;
            if (is_int($data['retry_after'] ?? null) || is_float($data['retry_after'] ?? null)) {
                $retryAfter = (float) $data['retry_after'];
            } elseif (is_numeric($responseHeaders['retry-after'] ?? null)) {
                $retryAfter = (float) $responseHeaders['retry-after'];
            }

            if ($status === 202) {
                // the page is still loading: wait as asked and repeat the same request
                if (!$this->pause($retryAfter ?? $this->retryDelay(), $deadline)) {
                    throw new PendingTimeoutException('PriceAPI: the page was still loading when the timeout ran out');
                }
                continue;
            }

            if (($status === 429 && ($error['code'] ?? '') === 'rate_limited') || $status >= 500) {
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

    private static function error(int $status, array $error, array $data, string $text, string $path): PriceApiException
    {
        $code = (string) (($error['code'] ?? '') !== '' ? $error['code'] : 'http_' . $status);
        $message = sprintf('PriceAPI %d %s: %s', $status, $code, $error['message'] ?? self::short($text));
        if ($status === 422 && $path === '/v1/price') {
            return new PageException($code, $message, isset($data['url']) ? $data : null, $error['page_title'] ?? null, $data);
        }
        return new PriceApiException($status, $code, $message, $data);
    }

    private static function short(string $text): string
    {
        return mb_strlen($text) > 300 ? mb_substr($text, 0, 300) . '...' : $text;
    }

    /**
     * The default transport on ext-curl.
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
