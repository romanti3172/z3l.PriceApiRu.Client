using System;
using System.Collections.Generic;

namespace z3l.PriceApiRu.Client;

/// <summary>Ошибка API (ответ 4xx/5xx) или не удалось получить ответ.</summary>
public class PriceApiException : Exception
{
    /// <summary>Создаёт исключение.</summary>
    /// <param name="statusCode">HTTP-код ответа; 0, если ответа не было.</param>
    /// <param name="code">Код ошибки API.</param>
    /// <param name="message">Текст ошибки.</param>
    /// <param name="responseBody">JSON ответа с ошибкой.</param>
    /// <param name="inner">Исходное исключение.</param>
    public PriceApiException(int statusCode, string code, string message, string? responseBody = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        ResponseBody = responseBody;
    }

    /// <summary>HTTP-код ответа; 0, если ответа не было (сетевой сбой, таймаут).</summary>
    public int StatusCode { get; }
    /// <summary>Код ошибки API: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, no_details, timeout...</summary>
    public string Code { get; }
    /// <summary>JSON ответа с ошибкой, если ответ был.</summary>
    public string? ResponseBody { get; }
}

/// <summary>
/// 422 запроса по ссылке на товар: страница не загрузилась (not_loaded, no_answer, too_large), это защита от ботов
/// (invalid_page) или сайт говорит, что такой страницы нет (not_found). Страница, которая загрузилась без цены или
/// описания, — не исключение, а обычный ответ (см. <see cref="PriceResult.PriceError"/>).
/// </summary>
public sealed class PriceApiPageException : PriceApiException
{
    /// <summary>Создаёт исключение.</summary>
    public PriceApiPageException(string code, string message, string? pageTitle, string? responseBody)
        : base(422, code, message, responseBody)
    {
        PageTitle = pageTitle;
    }

    /// <summary>Заголовок загруженной страницы (&lt;title&gt;), если он есть: видно, что пришло вместо товара.</summary>
    public string? PageTitle { get; }
}

/// <summary>Общий таймаут истёк, а страница ещё грузилась (или API продолжал отвечать сбоем).</summary>
public sealed class PriceApiTimeoutException : PriceApiException
{
    /// <summary>Создаёт исключение.</summary>
    public PriceApiTimeoutException(string message, IReadOnlyList<PricesItem>? partialResults = null, Exception? inner = null)
        : base(0, "timeout", message, null, inner)
    {
        PartialResults = partialResults;
    }

    /// <summary>Для пакета ссылок: готовые ссылки (статус ok или error) в порядке запроса.</summary>
    public IReadOnlyList<PricesItem>? PartialResults { get; }
}
