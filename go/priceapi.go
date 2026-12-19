// Package priceapi is a client of PriceAPI (priceapi.ru): price, stock and details of a product
// by its page URL.
//
// Every method waits for pages that are still loading (HTTP 202 / status "pending"): it sleeps
// retry_after seconds and repeats the same request until the answer is ready or the overall
// timeout (or the context) runs out. Rate limits (429 rate_limited), 5xx and network failures are
// retried with a pause too; any other error is returned at once as *Error.
package priceapi

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math"
	"net/http"
	"strconv"
	"strings"
	"time"
)

// MaxBatch is how many URLs the API takes in one /v1/prices request; longer lists are sent in parts.
const MaxBatch = 100

// DefaultBaseURL is the Russian site; use https://urltoprice.com for the international one.
const DefaultBaseURL = "https://priceapi.ru"

// Spec is one characteristic of a product.
type Spec struct {
	Name  string `json:"name"`
	Value string `json:"value"`
}

// Table is a table of sizes or models of a product.
type Table struct {
	Title   *string    `json:"title"`
	Columns []string   `json:"columns"`
	Rows    [][]string `json:"rows"`
}

// Details is what the page tells about the product; any field may be empty.
type Details struct {
	Image       *string  `json:"image"`
	Images      []string `json:"images"`
	Description *string  `json:"description"`
	Brand       *string  `json:"brand"`
	MPN         *string  `json:"mpn"` // the maker's part number
	SKU         *string  `json:"sku"` // the store's own article number
	Specs       []Spec   `json:"specs"`
	Categories  []string `json:"categories"` // from the breadcrumb, the widest first
	Tables      []Table  `json:"tables"`
}

// Price is the answer of /v1/price.
type Price struct {
	URL       string     `json:"url"`
	Price     *float64   `json:"price"`     // nil if out of stock and no price shown
	OldPrice  *float64   `json:"old_price"` // the crossed out price, nil when there is none
	Currency  *string    `json:"currency"`  // ISO 4217
	InStock   *bool      `json:"in_stock"`
	Stock     string     `json:"stock"` // in_stock, on_order, in_transit, out_of_stock, unknown
	Title     *string    `json:"title"`
	Details   *Details   `json:"details"`
	Source    string     `json:"source"` // jsonld, microdata, meta, site, vision
	City      *string    `json:"city"`
	CheckedAt *time.Time `json:"checked_at"`
	Cached    bool       `json:"cached"`
}

// ErrorInfo is the error object of an answer.
type ErrorInfo struct {
	Code      string  `json:"code"`
	Message   string  `json:"message"`
	PageTitle *string `json:"page_title"`
}

// PricesItem is one URL of /v1/prices: status "ok" carries the price fields, "error" carries Error.
type PricesItem struct {
	URL       string     `json:"url"`
	Status    string     `json:"status"`
	Price     *float64   `json:"price"`
	OldPrice  *float64   `json:"old_price"`
	Currency  *string    `json:"currency"`
	InStock   *bool      `json:"in_stock"`
	Stock     string     `json:"stock"`
	Title     *string    `json:"title"`
	Details   *Details   `json:"details"`
	Source    string     `json:"source"`
	City      *string    `json:"city"`
	Error     *ErrorInfo `json:"error"`
	CheckedAt *time.Time `json:"checked_at"`
	Cached    bool       `json:"cached"`
}

// SearchItem is a product on a page of search results or of a category.
type SearchItem struct {
	URL      string   `json:"url"`
	Title    *string  `json:"title"`
	Brand    *string  `json:"brand"`
	Price    *float64 `json:"price"`
	OldPrice *float64 `json:"old_price"`
	Currency *string  `json:"currency"`
	InStock  *bool    `json:"in_stock"`
	Stock    string   `json:"stock"`
	Rating   *float64 `json:"rating"`
	Reviews  *int     `json:"reviews"`
	Seller   *string  `json:"seller"`
}

// SearchResult is the answer of /v1/search.
type SearchResult struct {
	Site      string       `json:"site"`
	Query     string       `json:"query"`
	Page      int          `json:"page"`
	City      *string      `json:"city"`
	Total     *int         `json:"total"`
	Items     []SearchItem `json:"items"`
	Cost      int          `json:"cost"`
	CheckedAt *time.Time   `json:"checked_at"`
	Cached    bool         `json:"cached"`
}

// CategoryResult is the answer of /v1/category.
type CategoryResult struct {
	Site      string       `json:"site"`
	URL       string       `json:"url"`
	Page      int          `json:"page"`
	City      *string      `json:"city"`
	Total     *int         `json:"total"`
	Items     []SearchItem `json:"items"`
	Cost      int          `json:"cost"`
	CheckedAt *time.Time   `json:"checked_at"`
	Cached    bool         `json:"cached"`
}

// Sites is the answer of /v1/sites.
type Sites struct {
	Categories []string `json:"categories"`
	Search     []string `json:"search"`
	Cities     []struct {
		Key  string `json:"key"`
		Name string `json:"name"`
	} `json:"cities"`
	CitySites []string `json:"city_sites"`
}

// Account is the answer of /v1/account.
type Account struct {
	Plan          *string    `json:"plan"`
	Active        bool       `json:"active"`
	PaidUntil     *time.Time `json:"paid_until"`
	MonthStart    *time.Time `json:"month_start"`
	MonthEnd      *time.Time `json:"month_end"`
	RequestsLimit int        `json:"requests_limit"`
	RequestsUsed  int        `json:"requests_used"`
	RequestsLeft  int        `json:"requests_left"`
	PerMinute     int        `json:"per_minute"`
}

// Error is an error answer of the API (4xx/5xx) or a failure to get one.
type Error struct {
	Status  int    // HTTP status; 0 when no answer came
	Code    string // invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout...
	Message string
	Body    []byte // the raw error answer
	// Partial is set for a 422 of /v1/price on a page that loaded without a price: title, stock, details.
	Partial *Price
	// PartialResults is set for a timeout of Prices: the URLs that did finish (ok or error).
	PartialResults []PricesItem
	err            error
}

func (e *Error) Error() string { return e.Message }
func (e *Error) Unwrap() error { return e.err }

// IsTimeout says the overall timeout ran out while the page was still loading.
func (e *Error) IsTimeout() bool { return e.Code == "timeout" }

// Options of the client; the zero value is fine.
type Options struct {
	BaseURL    string        // DefaultBaseURL if empty
	Timeout    time.Duration // overall time for one call, waits and retries included; 5 minutes if 0
	Wait       int           // seconds the server holds one request waiting for the page, 0..120; 60 if 0
	RetryDelay time.Duration // pause before a retry when the API does not say how long; 5 s if 0
	HTTPClient *http.Client  // http.DefaultClient if nil

	sleep func(ctx context.Context, d time.Duration) error
	now   func() time.Time
}

// Client of PriceAPI. It is safe for concurrent use.
type Client struct {
	apiKey string
	o      Options
}

// New makes a client with the key from https://priceapi.ru/cabinet/keys (pa_...).
func New(apiKey string, options *Options) *Client {
	o := Options{}
	if options != nil {
		o = *options
	}
	if o.BaseURL == "" {
		o.BaseURL = DefaultBaseURL
	}
	o.BaseURL = strings.TrimRight(o.BaseURL, "/")
	if o.Timeout <= 0 {
		o.Timeout = 5 * time.Minute
	}
	if o.Wait <= 0 {
		o.Wait = 60
	}
	if o.RetryDelay <= 0 {
		o.RetryDelay = 5 * time.Second
	}
	if o.HTTPClient == nil {
		o.HTTPClient = http.DefaultClient
	}
	if o.sleep == nil {
		o.sleep = func(ctx context.Context, d time.Duration) error {
			t := time.NewTimer(d)
			defer t.Stop()
			select {
			case <-ctx.Done():
				return ctx.Err()
			case <-t.C:
				return nil
			}
		}
	}
	if o.now == nil {
		o.now = time.Now
	}
	return &Client{apiKey: strings.TrimSpace(apiKey), o: o}
}

// PriceOptions are the parameters of Price and Prices.
type PriceOptions struct {
	MaxAge  int           // seconds a stored result counts as fresh (300..604800); server default if 0
	City    string        // city key, see Sites
	Timeout time.Duration // overall time of this call; the client's Timeout if 0
}

// ListOptions are the parameters of Search and Category.
type ListOptions struct {
	Page    int // 1..50
	MaxAge  int // seconds a stored page counts as fresh (60..3600)
	City    string
	Timeout time.Duration
}

// Price returns price, stock and details by a product page URL (POST /v1/price).
// A page that did not load or has no price is an *Error with Status 422 (Partial has what was found).
func (c *Client) Price(ctx context.Context, url string, opt *PriceOptions) (*Price, error) {
	if opt == nil {
		opt = &PriceOptions{}
	}
	var p Price
	err := c.send(ctx, http.MethodPost, "/v1/price", func(wait int) any {
		return map[string]any{"url": url, "wait": wait, "max_age": omit(opt.MaxAge), "city": omitS(opt.City)}
	}, c.deadline(opt.Timeout), &p)
	if err != nil {
		return nil, err
	}
	return &p, nil
}

// Prices returns the prices of many URLs (POST /v1/prices, by 100). It waits until no URL is pending,
// repeating the request only for the pending ones. Every URL comes back once, with status ok or error,
// in the order given (URL is the normalized URL). On a timeout the finished ones are in Error.PartialResults.
func (c *Client) Prices(ctx context.Context, urls []string, opt *PriceOptions) ([]PricesItem, error) {
	if opt == nil {
		opt = &PriceOptions{}
	}
	var given []string
	for _, u := range urls {
		if u != "" {
			given = append(given, u)
		}
	}
	deadline := c.deadline(opt.Timeout)
	var result []PricesItem
	for start := 0; start < len(given); start += MaxBatch {
		pending := given[start:min(start+MaxBatch, len(given))]
		var order []PricesItem
		first := true
		for {
			send := pending
			var answer struct {
				Results    []PricesItem `json:"results"`
				RetryAfter *float64     `json:"retry_after"`
			}
			err := c.send(ctx, http.MethodPost, "/v1/prices", func(wait int) any {
				return map[string]any{"urls": send, "wait": wait, "max_age": omit(opt.MaxAge), "city": omitS(opt.City)}
			}, deadline, &answer)
			if err != nil {
				return nil, err
			}
			if first {
				order, first = answer.Results, false
			} else {
				done := map[string]PricesItem{}
				for _, it := range answer.Results {
					if _, ok := done[it.URL]; !ok {
						done[it.URL] = it
					}
				}
				for i, it := range order {
					if d, ok := done[it.URL]; ok && it.Status == "pending" {
						order[i] = d
					}
				}
			}
			pending = pending[:0:0]
			seen := map[string]bool{}
			for _, it := range order {
				if it.Status == "pending" && !seen[it.URL] {
					seen[it.URL] = true
					pending = append(pending, it.URL)
				}
			}
			if len(pending) == 0 {
				break
			}
			pause := c.o.RetryDelay
			if answer.RetryAfter != nil && *answer.RetryAfter > 0 {
				pause = seconds(*answer.RetryAfter)
			}
			ok, err := c.pause(ctx, pause, deadline)
			if err != nil {
				return nil, err
			}
			if !ok {
				for _, it := range order {
					if it.Status != "pending" {
						result = append(result, it)
					}
				}
				return nil, &Error{Code: "timeout", PartialResults: result,
					Message: fmt.Sprintf("PriceAPI: %d page(s) were still loading when the timeout ran out", len(pending))}
			}
		}
		result = append(result, order...)
	}
	return result, nil
}

// Search returns a page of a store's own search results (POST /v1/search).
func (c *Client) Search(ctx context.Context, site, query string, opt *ListOptions) (*SearchResult, error) {
	if opt == nil {
		opt = &ListOptions{}
	}
	var r SearchResult
	err := c.send(ctx, http.MethodPost, "/v1/search", func(wait int) any {
		return map[string]any{"site": site, "query": query, "wait": wait, "page": omit(opt.Page), "max_age": omit(opt.MaxAge), "city": omitS(opt.City)}
	}, c.deadline(opt.Timeout), &r)
	if err != nil {
		return nil, err
	}
	return &r, nil
}

// Category returns a page of the products of a store's category by its link (POST /v1/category).
func (c *Client) Category(ctx context.Context, url string, opt *ListOptions) (*CategoryResult, error) {
	if opt == nil {
		opt = &ListOptions{}
	}
	var r CategoryResult
	err := c.send(ctx, http.MethodPost, "/v1/category", func(wait int) any {
		return map[string]any{"url": url, "wait": wait, "page": omit(opt.Page), "max_age": omit(opt.MaxAge), "city": omitS(opt.City)}
	}, c.deadline(opt.Timeout), &r)
	if err != nil {
		return nil, err
	}
	return &r, nil
}

// Sites returns the sites of search and categories and the city keys (GET /v1/sites). Free.
func (c *Client) Sites(ctx context.Context) (*Sites, error) {
	var s Sites
	if err := c.send(ctx, http.MethodGet, "/v1/sites", nil, c.deadline(0), &s); err != nil {
		return nil, err
	}
	return &s, nil
}

// Account returns the plan and the responses left this month (GET /v1/account). Free.
func (c *Client) Account(ctx context.Context) (*Account, error) {
	var a Account
	if err := c.send(ctx, http.MethodGet, "/v1/account", nil, c.deadline(0), &a); err != nil {
		return nil, err
	}
	return &a, nil
}

func omit(v int) any {
	if v == 0 {
		return nil
	}
	return v
}

func omitS(v string) any {
	if v == "" {
		return nil
	}
	return v
}

func seconds(s float64) time.Duration { return time.Duration(s * float64(time.Second)) }

func (c *Client) deadline(timeout time.Duration) time.Time {
	if timeout <= 0 {
		timeout = c.o.Timeout
	}
	return c.o.now().Add(timeout)
}

// pause sleeps unless the pause would go past the deadline: false then.
func (c *Client) pause(ctx context.Context, d time.Duration, deadline time.Time) (bool, error) {
	if d < 0 {
		d = 0
	}
	if !c.o.now().Add(d).Before(deadline) {
		return false, nil
	}
	return true, c.o.sleep(ctx, d)
}

func (c *Client) backoff(failures int) time.Duration {
	d := float64(c.o.RetryDelay) * math.Pow(2, float64(min(failures-1, 5)))
	return time.Duration(math.Min(d, float64(30*time.Second)))
}

func (c *Client) send(ctx context.Context, method, path string, makeBody func(wait int) any, deadline time.Time, out any) error {
	failures := 0
	for {
		left := deadline.Sub(c.o.now())
		if left <= 0 {
			return &Error{Code: "timeout", Message: "PriceAPI: the timeout ran out"}
		}
		wait := max(0, min(c.o.Wait, 120, int(left/time.Second)))

		var body io.Reader
		if makeBody != nil {
			m := makeBody(wait).(map[string]any)
			for k, v := range m {
				if v == nil {
					delete(m, k)
				}
			}
			b, err := json.Marshal(m)
			if err != nil {
				return err
			}
			body = bytes.NewReader(b)
		}
		attempt, cancel := context.WithTimeout(ctx, time.Duration(wait+30)*time.Second)
		req, err := http.NewRequestWithContext(attempt, method, c.o.BaseURL+path, body)
		if err != nil {
			cancel()
			return err
		}
		req.Header.Set("Authorization", "Bearer "+c.apiKey)
		req.Header.Set("Accept", "application/json")
		req.Header.Set("User-Agent", "z3l-priceapiru-client-go")
		if body != nil {
			req.Header.Set("Content-Type", "application/json")
		}

		resp, err := c.o.HTTPClient.Do(req)
		var text []byte
		if err == nil {
			text, err = io.ReadAll(resp.Body)
			resp.Body.Close()
		}
		cancel()
		if err != nil {
			if ctx.Err() != nil {
				return ctx.Err()
			}
			// network failure or a hung connection: retry with a growing pause
			failures++
			ok, perr := c.pause(ctx, c.backoff(failures), deadline)
			if perr != nil {
				return perr
			}
			if !ok {
				return &Error{Code: "timeout", Message: "PriceAPI: no answer before the timeout: " + err.Error(), err: err}
			}
			continue
		}

		status := resp.StatusCode
		if status == http.StatusOK {
			if err := json.Unmarshal(text, out); err != nil {
				return &Error{Status: 200, Code: "invalid_answer", Message: "PriceAPI: the answer is not the expected JSON: " + short(text), Body: text, err: err}
			}
			return nil
		}

		var answer struct {
			Error      *ErrorInfo `json:"error"`
			RetryAfter *float64   `json:"retry_after"`
		}
		_ = json.Unmarshal(text, &answer)
		var retryAfter *time.Duration
		if answer.RetryAfter != nil {
			d := seconds(*answer.RetryAfter)
			retryAfter = &d
		} else if s, err := strconv.ParseFloat(resp.Header.Get("Retry-After"), 64); err == nil {
			d := seconds(s)
			retryAfter = &d
		}
		info := ErrorInfo{}
		if answer.Error != nil {
			info = *answer.Error
		}

		if status == http.StatusAccepted {
			// the page is still loading: wait as asked and repeat the same request
			pause := c.o.RetryDelay
			if retryAfter != nil {
				pause = *retryAfter
			}
			ok, err := c.pause(ctx, pause, deadline)
			if err != nil {
				return err
			}
			if !ok {
				return &Error{Code: "timeout", Message: "PriceAPI: the page was still loading when the timeout ran out"}
			}
			continue
		}

		if status == http.StatusTooManyRequests && info.Code == "rate_limited" || status >= 500 {
			failures++
			pause := c.backoff(failures)
			if retryAfter != nil {
				pause = *retryAfter
			} else if status == http.StatusTooManyRequests {
				pause = 10 * time.Second
			}
			ok, err := c.pause(ctx, pause, deadline)
			if err != nil {
				return err
			}
			if ok {
				continue
			}
		}

		return makeError(status, info, text, path)
	}
}

func makeError(status int, info ErrorInfo, text []byte, path string) *Error {
	code := info.Code
	if code == "" {
		code = "http_" + strconv.Itoa(status)
	}
	msg := info.Message
	if msg == "" {
		msg = short(text)
	}
	e := &Error{Status: status, Code: code, Message: fmt.Sprintf("PriceAPI %d %s: %s", status, code, msg), Body: text}
	if status == http.StatusUnprocessableEntity && path == "/v1/price" {
		var p Price
		if json.Unmarshal(text, &p) == nil && p.URL != "" {
			e.Partial = &p
		}
	}
	return e
}

func short(b []byte) string {
	s := string(b)
	if len([]rune(s)) > 300 {
		return string([]rune(s)[:300]) + "..."
	}
	return s
}

// AsError returns the *Error inside err, if any.
func AsError(err error) (*Error, bool) {
	var e *Error
	ok := errors.As(err, &e)
	return e, ok
}
