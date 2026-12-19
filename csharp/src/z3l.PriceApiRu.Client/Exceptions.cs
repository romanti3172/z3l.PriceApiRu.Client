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
    /// <summary>Код ошибки API: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout...</summary>
    public string Code { get; }
    /// <summary>JSON ответа с ошибкой, если ответ был.</summary>
    public string? ResponseBody { get; }
}

/// <summary>
/// 422: страница не загрузилась или на ней нет цены. Если страница загрузилась, в <see cref="Partial"/>
/// то, что на ней нашлось: название, наличие, характеристики.
/// </summary>
public sealed class PriceApiPageException : PriceApiException
{
    /// <summary>Создаёт исключение.</summary>
    public PriceApiPageException(string code, string message, PriceResult? partial, string? pageTitle, string? responseBody)
        : base(422, code, message, responseBody)
    {
        Partial = partial;
        PageTitle = pageTitle;
    }

    /// <summary>Поля страницы без цены (Price = null); null, если страница не загрузилась.</summary>
    public PriceResult? Partial { get; }
    /// <summary>Заголовок страницы, если он есть.</summary>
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
