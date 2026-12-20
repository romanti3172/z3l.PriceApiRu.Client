<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/** Ошибка API (ответ 4xx/5xx) или не удалось получить ответ. */
class PriceApiException extends \RuntimeException
{
    /**
     * Создаёт исключение.
     *
     * @param int $status HTTP-код ответа; 0, если ответа не было
     * @param string $errorCode код ошибки API: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout...
     * @param array<string,mixed>|null $body ответ с ошибкой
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

    /** HTTP-код ответа; 0, если ответа не было. */
    public function getStatus(): int
    {
        return $this->status;
    }

    /** Код ошибки API (getCode() исключения — это HTTP-код). */
    public function getErrorCode(): string
    {
        return $this->errorCode;
    }

    /**
     * Ответ с ошибкой.
     *
     * @return array<string,mixed>|null
     */
    public function getBody(): ?array
    {
        return $this->body;
    }
}

/**
 * 422 запроса по ссылке на товар: страница не загрузилась, на ней нет цены (price()), описания (details(), код
 * no_details) или ни того, ни другого (product()). В getPartial() — то, что на странице нашлось.
 */
final class PageException extends PriceApiException
{
    /**
     * Создаёт исключение.
     *
     * @param array<string,mixed>|null $partial поля загрузившейся страницы
     * @param array<string,mixed>|null $body ответ с ошибкой
     */
    public function __construct(string $errorCode, string $message, private readonly ?array $partial, private readonly ?string $pageTitle, ?array $body)
    {
        parent::__construct(422, $errorCode, $message, $body);
    }

    /**
     * Поля загрузившейся страницы в виде ответа product(): без цены (price = null) — название, наличие (stock),
     * продавец, а для details() и product() ещё и описание (details); при no_details — поля цены.
     *
     * @return array<string,mixed>|null null, если страница не загрузилась
     */
    public function getPartial(): ?array
    {
        return $this->partial;
    }

    /** Заголовок страницы. */
    public function getPageTitle(): ?string
    {
        return $this->pageTitle;
    }
}

/** Общий таймаут истёк, а страница ещё грузилась. */
final class PendingTimeoutException extends PriceApiException
{
    /**
     * Создаёт исключение.
     *
     * @param list<array<string,mixed>>|null $partialResults готовые ссылки пакета
     */
    public function __construct(string $message, private readonly ?array $partialResults = null, ?\Throwable $previous = null)
    {
        parent::__construct(0, 'timeout', $message, null, $previous);
    }

    /**
     * Для пакета ссылок: готовые ссылки (ok или error) в порядке запроса.
     *
     * @return list<array<string,mixed>>|null
     */
    public function getPartialResults(): ?array
    {
        return $this->partialResults;
    }
}

/** Бросается транспортом, когда HTTP-ответа нет: соединение отклонено, оборвано или зависло. */
final class TransportException extends \RuntimeException
{
}
