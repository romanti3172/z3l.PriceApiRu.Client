using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace z3l.PriceApiRu.Client;

/// <summary>Price of one product page: the answer of /v1/price.</summary>
public sealed class PriceResult
{
    /// <summary>The normalized URL: tracking parameters and fragment removed.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Current price; null if the product is out of stock and the page shows no price.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>The crossed out price before the discount; null when there is none.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>ISO 4217 code (RUB, KZT, USD...), null if the store does not say.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>true: can be bought; false: out of stock or pre-order only; null: the page does not say.</summary>
    [JsonPropertyName("in_stock")] public bool? InStock { get; set; }
    /// <summary>in_stock, on_order, in_transit, out_of_stock or unknown.</summary>
    [JsonPropertyName("stock")] public string? Stock { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("details")] public ProductDetails? Details { get; set; }
    /// <summary>Where the price came from: jsonld, microdata, meta, site or vision.</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
    /// <summary>The city the price is for, null if not known.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>When the page was loaded, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
    /// <summary>true if the answer comes from a stored load no older than max_age.</summary>
    [JsonPropertyName("cached")] public bool Cached { get; set; }
}

/// <summary>What the page tells about the product; any field may be null.</summary>
public sealed class ProductDetails
{
    [JsonPropertyName("image")] public string? Image { get; set; }
    [JsonPropertyName("images")] public List<string>? Images { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("brand")] public string? Brand { get; set; }
    /// <summary>The maker's part number.</summary>
    [JsonPropertyName("mpn")] public string? Mpn { get; set; }
    /// <summary>The store's own article number.</summary>
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    [JsonPropertyName("specs")] public List<ProductSpec>? Specs { get; set; }
    /// <summary>Categories from the breadcrumb, the widest first.</summary>
    [JsonPropertyName("categories")] public List<string>? Categories { get; set; }
    [JsonPropertyName("tables")] public List<ProductTable>? Tables { get; set; }
}

public sealed class ProductSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
}

public sealed class ProductTable
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("columns")] public List<string>? Columns { get; set; }
    [JsonPropertyName("rows")] public List<List<string>>? Rows { get; set; }
}

/// <summary>One URL of a batch (/v1/prices): status ok carries the price fields, error carries <see cref="Error"/>.</summary>
public sealed class PricesItem
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>ok or error (pending never reaches the caller: the client waits for it).</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("in_stock")] public bool? InStock { get; set; }
    [JsonPropertyName("stock")] public string? Stock { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("details")] public ProductDetails? Details { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("city")] public string? City { get; set; }
    [JsonPropertyName("error")] public ApiErrorInfo? Error { get; set; }
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
    [JsonPropertyName("cached")] public bool Cached { get; set; }

    [JsonIgnore] public bool IsOk => Status == "ok";
}

public sealed class ApiErrorInfo
{
    /// <summary>Machine-readable code: invalid_url, no_price, not_loaded, rate_limited...</summary>
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("message")] public string? Message { get; set; }
    /// <summary>The title of the page that loaded without a price, when there is one.</summary>
    [JsonPropertyName("page_title")] public string? PageTitle { get; set; }
}

/// <summary>A product on a page of search results or of a category.</summary>
public sealed class SearchItem
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("brand")] public string? Brand { get; set; }
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("in_stock")] public bool? InStock { get; set; }
    [JsonPropertyName("stock")] public string? Stock { get; set; }
    [JsonPropertyName("rating")] public decimal? Rating { get; set; }
    [JsonPropertyName("reviews")] public int? Reviews { get; set; }
    [JsonPropertyName("seller")] public string? Seller { get; set; }
}

/// <summary>A page of a store's search results: the answer of /v1/search.</summary>
public sealed class SearchResult
{
    [JsonPropertyName("site")] public string Site { get; set; } = "";
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>How many products the site found in all.</summary>
    [JsonPropertyName("total")] public int? Total { get; set; }
    [JsonPropertyName("items")] public List<SearchItem> Items { get; set; } = new();
    /// <summary>Responses of the quota this answer took.</summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
    [JsonPropertyName("cached")] public bool Cached { get; set; }
}

/// <summary>A page of a category: the answer of /v1/category.</summary>
public sealed class CategoryResult
{
    [JsonPropertyName("site")] public string Site { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("city")] public string? City { get; set; }
    [JsonPropertyName("total")] public int? Total { get; set; }
    [JsonPropertyName("items")] public List<SearchItem> Items { get; set; } = new();
    [JsonPropertyName("cost")] public int Cost { get; set; }
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
    [JsonPropertyName("cached")] public bool Cached { get; set; }
}

/// <summary>Where search and categories work, and the city keys: the answer of /v1/sites.</summary>
public sealed class SitesInfo
{
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = new();
    [JsonPropertyName("search")] public List<string> Search { get; set; } = new();
    [JsonPropertyName("cities")] public List<CityInfo> Cities { get; set; } = new();
    [JsonPropertyName("city_sites")] public List<string> CitySites { get; set; } = new();
}

public sealed class CityInfo
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>The plan and the remaining quota: the answer of /v1/account.</summary>
public sealed class AccountInfo
{
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("paid_until")] public DateTimeOffset? PaidUntil { get; set; }
    [JsonPropertyName("month_start")] public DateTimeOffset? MonthStart { get; set; }
    [JsonPropertyName("month_end")] public DateTimeOffset? MonthEnd { get; set; }
    [JsonPropertyName("requests_limit")] public int RequestsLimit { get; set; }
    [JsonPropertyName("requests_used")] public int RequestsUsed { get; set; }
    [JsonPropertyName("requests_left")] public int RequestsLeft { get; set; }
    [JsonPropertyName("per_minute")] public int PerMinute { get; set; }
}

/// <summary>Parameters of /v1/price and /v1/prices.</summary>
public sealed class PriceOptions
{
    /// <summary>How many seconds a stored result counts as fresh (300..604800, server default 3600).</summary>
    public int? MaxAge { get; set; }
    /// <summary>City key, see <see cref="PriceApiClient.GetSitesAsync"/>.</summary>
    public string? City { get; set; }
    /// <summary>Overall time to wait for the answer, pending pages included. Default: <see cref="PriceApiClientOptions.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; set; }
}

/// <summary>Parameters of /v1/search and /v1/category.</summary>
public sealed class ListOptions
{
    /// <summary>Page of results, 1..50.</summary>
    public int? Page { get; set; }
    /// <summary>How many seconds a stored page counts as fresh (60..3600, server default 600).</summary>
    public int? MaxAge { get; set; }
    public string? City { get; set; }
    /// <summary>Overall time to wait for the answer. Default: <see cref="PriceApiClientOptions.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; set; }
}
