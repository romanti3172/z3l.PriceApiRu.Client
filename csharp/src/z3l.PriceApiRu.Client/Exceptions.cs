using System;
using System.Collections.Generic;

namespace z3l.PriceApiRu.Client;

/// <summary>An error answer of the API (4xx/5xx) or a failure to get one.</summary>
public class PriceApiException : Exception
{
    public PriceApiException(int statusCode, string code, string message, string? responseBody = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        ResponseBody = responseBody;
    }

    /// <summary>HTTP status; 0 when no answer came (network failure, timeout).</summary>
    public int StatusCode { get; }
    /// <summary>The API's machine-readable code: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price...</summary>
    public string Code { get; }
    /// <summary>The raw JSON of the error answer, if any.</summary>
    public string? ResponseBody { get; }
}

/// <summary>422: the page did not load or has no price. <see cref="Partial"/> holds what was found on it (title, stock, details) when it loaded.</summary>
public sealed class PriceApiPageException : PriceApiException
{
    public PriceApiPageException(string code, string message, PriceResult? partial, string? pageTitle, string? responseBody)
        : base(422, code, message, responseBody)
    {
        Partial = partial;
        PageTitle = pageTitle;
    }

    /// <summary>The fields read from a page without a price (price null), or null if it did not load.</summary>
    public PriceResult? Partial { get; }
    public string? PageTitle { get; }
}

/// <summary>The overall timeout ran out while the page was still loading (or the API kept failing).</summary>
public sealed class PriceApiTimeoutException : PriceApiException
{
    public PriceApiTimeoutException(string message, IReadOnlyList<PricesItem>? partialResults = null, Exception? inner = null)
        : base(0, "timeout", message, null, inner)
    {
        PartialResults = partialResults;
    }

    /// <summary>For a batch: the URLs that did finish (status ok or error), in the order given.</summary>
    public IReadOnlyList<PricesItem>? PartialResults { get; }
}
