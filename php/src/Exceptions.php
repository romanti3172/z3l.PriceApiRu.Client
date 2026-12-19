<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/** An error answer of the API (4xx/5xx) or a failure to get one. */
class PriceApiException extends \RuntimeException
{
    /**
     * @param int $status HTTP status; 0 when no answer came
     * @param string $errorCode invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout...
     * @param array<string,mixed>|null $body the error answer
     */
    public function __construct(
        private readonly int $status,
        private readonly string $errorCode,
        string $message,
        private readonly ?array $body = null,
        ?\Throwable $previous = null,
    ) {
        parent::__construct($message, $status, $previous);
    }

    public function getStatus(): int
    {
        return $this->status;
    }

    /** The API's machine-readable code (getCode() of an exception is the HTTP status). */
    public function getErrorCode(): string
    {
        return $this->errorCode;
    }

    /** @return array<string,mixed>|null */
    public function getBody(): ?array
    {
        return $this->body;
    }
}

/** 422: the page did not load or has no price. getPartial() holds what was found on it. */
final class PageException extends PriceApiException
{
    /**
     * @param array<string,mixed>|null $partial
     * @param array<string,mixed>|null $body
     */
    public function __construct(string $errorCode, string $message, private readonly ?array $partial, private readonly ?string $pageTitle, ?array $body)
    {
        parent::__construct(422, $errorCode, $message, $body);
    }

    /** @return array<string,mixed>|null title, in_stock, stock, details of a page without a price; null if it did not load */
    public function getPartial(): ?array
    {
        return $this->partial;
    }

    public function getPageTitle(): ?string
    {
        return $this->pageTitle;
    }
}

/** The overall timeout ran out while the page was still loading. */
final class PendingTimeoutException extends PriceApiException
{
    /** @param list<array<string,mixed>>|null $partialResults */
    public function __construct(string $message, private readonly ?array $partialResults = null, ?\Throwable $previous = null)
    {
        parent::__construct(0, 'timeout', $message, null, $previous);
    }

    /** @return list<array<string,mixed>>|null for a batch: the URLs that did finish (ok or error) */
    public function getPartialResults(): ?array
    {
        return $this->partialResults;
    }
}

/** Thrown by a transport when no HTTP answer came (connection refused, reset, timed out). */
final class TransportException extends \RuntimeException
{
}
