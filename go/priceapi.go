// Package priceapi — клиент PriceAPI (priceapi.ru): цена, наличие и характеристики товара
// по ссылке на его страницу.
//
// Каждый метод сам дожидается загрузки страницы: если API ответил 202 (status "pending"), клиент
// спит retry_after секунд и повторяет тот же запрос, пока не придёт готовый ответ или не истечёт
// общий таймаут (или контекст). Превышение лимита в минуту (429 rate_limited), ответы 5xx и сетевые
// сбои тоже повторяются с паузой; остальные ошибки сразу возвращаются как *Error.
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

// MaxBatch — сколько ссылок API принимает в одном запросе /v1/prices; длинные списки отправляются частями.
const MaxBatch = 100

// DefaultBaseURL — адрес API по умолчанию; для международного сайта — https://urltoprice.com.
const DefaultBaseURL = "https://priceapi.ru"

// Spec — одна характеристика товара. Основные характеристики недвижимости и авто несут ещё постоянный
// ключ и значение в одной единице: числом (64.3 для «64,3 м²») или кодом из короткого списка (at для «автоматическая»).
type Spec struct {
	Name   string   `json:"name"`
	Value  string   `json:"value"`
	Key    *string  `json:"key"`    // area, rooms, floor, year, mileage...; nil у остальных
	Number *float64 `json:"number"` // значение числом; nil, если оно не число или у характеристики нет ключа
	Code   *string  `json:"code"`   // значение кодом; nil у остальных
}

// Warning — предупреждение в обычном ответе: запрос выполнен, но не совсем как просили (константы Warning*).
type Warning struct {
	Code    string `json:"code"`
	Message string `json:"message"`
	// Links — у WarningBrandPage ссылки на категории бренда (их товары — через Category); у остальных кодов nil.
	Links []string `json:"links"`
}

// Коды предупреждений (Warning.Code).
const (
	// WarningCityNotSupported — параметр city для этого сайта не поддерживается: цена — та, что сайт показывает без выбора города.
	WarningCityNotSupported = "city_not_supported"
	// WarningCityNotAvailable — сайт цену по городу знает, но не для этого города: цена — для города сайта по умолчанию.
	WarningCityNotAvailable = "city_not_available"
	// WarningBrandPage — поиск (dns-shop.ru): запрос — название бренда, и магазин показал страницу бренда вместо поиска;
	// товары — те немногие, что на этой странице, а Warning.Links — ссылки на категории бренда (спросите их через Category).
	WarningBrandPage = "brand_page"
)

// Table — таблица размеров или моделей со страницы товара.
type Table struct {
	Title   *string    `json:"title"`
	Columns []string   `json:"columns"`
	Rows    [][]string `json:"rows"`
}

// Details — что страница сообщает о товаре; любое поле может быть пустым.
type Details struct {
	Image       *string  `json:"image"`
	Images      []string `json:"images"`
	Description *string  `json:"description"`
	Brand       *string  `json:"brand"`
	MPN         *string  `json:"mpn"`     // артикул производителя
	SKU         *string  `json:"sku"`     // артикул магазина
	Rating      *float64 `json:"rating"`  // оценка покупателей по пятибалльной шкале
	Reviews     *int     `json:"reviews"` // сколько отзывов за оценкой (оценок, если магазин сообщает только их)
	Specs       []Spec   `json:"specs"`
	Categories  []string `json:"categories"` // из «хлебных крошек», от самой широкой
	Tables      []Table  `json:"tables"`
	// Variants — размеры и цвета с ценой и наличием; что заполнено, зависит от магазина.
	Variants []Variant `json:"variants"`
	// Offers — предложения других продавцов того же товара, если карточка их перечисляет.
	Offers []Offer `json:"offers"`
}

// Значения поля Stock.
const (
	StockInStock     = "in_stock"     // можно купить
	StockOnOrder     = "on_order"     // под заказ или предзаказ
	StockInTransit   = "in_transit"   // в пути в магазин
	StockOfflineOnly = "offline_only" // только в магазинах сети, не онлайн
	StockReserved    = "reserved"     // единственный экземпляр (ресейл) зарезервирован или снят продавцом на время: не продан, может вернуться
	StockOutOfStock  = "out_of_stock" // нет в наличии
	StockUnknown     = "unknown"      // страница не сообщает
)

// Variant — размер или цвет товара; цены — в валюте ответа.
type Variant struct {
	URL      *string  `json:"url"` // ссылка на вариант (точная цена — через Price); nil, если размер выбирается на той же странице
	Color    *string  `json:"color"`
	Size     *string  `json:"size"`     // размер, как его называет магазин: 48, 42-44
	SizeAlt  *string  `json:"size_alt"` // другое обозначение размера: M для 48
	Current  bool     `json:"current"`  // вариант, который открывает запрошенная ссылка
	Price    *float64 `json:"price"`
	OldPrice *float64 `json:"old_price"`
	Stock    string   `json:"stock"`    // см. константы Stock*
	Quantity *int     `json:"quantity"` // сколько штук у магазина, если он говорит
	Image    *string  `json:"image"`
	Specs    []Spec   `json:"specs"` // параметры именно этого варианта из его строки (единица, масса исполнения), а не товара
}

// Offer — предложение продавца на карточке товара; цены — в валюте ответа.
type Offer struct {
	URL      *string  `json:"url"`
	Seller   *string  `json:"seller"`
	Current  bool     `json:"current"` // предложение, которое открывает запрошенная ссылка
	Price    *float64 `json:"price"`
	OldPrice *float64 `json:"old_price"`
	Stock    string   `json:"stock"`    // см. константы Stock*
	Quantity *int     `json:"quantity"` // сколько штук у продавца, если он говорит
}

// Price — ответ /v1/price: цена товара по ссылке.
type Price struct {
	URL      string   `json:"url"`
	Price    *float64 `json:"price"`     // nil, если товара нет и цена не показана
	OldPrice *float64 `json:"old_price"` // зачёркнутая цена до скидки, nil, если её нет
	Currency *string  `json:"currency"`  // код валюты ISO 4217
	Stock    string   `json:"stock"`     // in_stock, on_order, in_transit, offline_only, reserved, out_of_stock, unknown (константы Stock*)
	Title    *string  `json:"title"`
	Seller   *string  `json:"seller"` // продавец на маркетплейсе; nil на сайте самого магазина или если страница не сообщает
	Source   *string  `json:"source"` // откуда цена: jsonld, microdata, meta, site, vision; nil, если цены нет
	// PriceError — почему нет цены, если страница загрузилась, а цены на ней нет: no_price («цена по запросу»),
	// price_not_in_text... Такой ответ лимит не тратит; Price = nil, остальное — что нашлось. nil, если цена есть.
	PriceError *ErrorInfo `json:"price_error"`
	City       *string    `json:"city"`
	// Cost — сколько запросов лимита занял ответ: 1, или 2, если применён город (сайт цену по городу знает и это не
	// его город по умолчанию); 0 — ответ лимит не тратит (страница без цены).
	Cost      int        `json:"cost"`
	Warnings  []Warning  `json:"warnings"` // например, что город к этому сайту не применить; nil, если их нет
	CheckedAt *time.Time `json:"checked_at"`
}

// DetailsResult — ответ /v1/details: описание товара из той же загрузки страницы, что и цена.
type DetailsResult struct {
	URL      string  `json:"url"`
	Title    *string `json:"title"`
	Seller   *string `json:"seller"`
	Currency *string `json:"currency"` // валюта цен размеров и предложений; nil, если на странице нет цены
	// Details — фото, описание, бренд, артикулы, оценка, характеристики, размеры, предложения. Если страница
	// загрузилась, а описания нет, — то немногое, что нашлось (категории, артикул), или nil; причина в DetailsError.
	Details *Details `json:"details"`
	// DetailsError — почему нет описания: no_details (или no_price — нет ни цены, ни описания). Такой ответ лимит
	// не тратит. nil, если описание есть.
	DetailsError *ErrorInfo `json:"-"`
	City         *string    `json:"city"`
	Cost         int        `json:"cost"`     // сколько запросов лимита занял ответ: 1; 0 — описания нет, лимит не тратится
	Warnings     []Warning  `json:"warnings"` // например, что город к этому сайту не применить; nil, если их нет
	CheckedAt    *time.Time `json:"checked_at"`
}

// Product — ответ /v1/product: цена и описание одним ответом. Если нашлось только одно из двух, другое nil,
// а PriceError говорит, почему нет цены.
type Product struct {
	URL      string   `json:"url"`
	Price    *float64 `json:"price"`
	OldPrice *float64 `json:"old_price"`
	Currency *string  `json:"currency"`
	Stock    string   `json:"stock"` // константы Stock*
	Title    *string  `json:"title"`
	Seller   *string  `json:"seller"`
	Source   *string  `json:"source"` // nil, если цены нет
	// Details — описание; без него — то немногое, что нашлось (категории, артикул), или nil.
	Details    *Details   `json:"details"`
	PriceError *ErrorInfo `json:"price_error"` // почему нет цены (no_price...); nil, если цена есть
	City       *string    `json:"city"`
	// Cost — сколько запросов лимита занял ответ: за цену 1 (2, если применён город) и 1 за описание, каждое —
	// только если оно есть; 0 — нет ни цены, ни описания, лимит не тратится.
	Cost      int        `json:"cost"`
	Warnings  []Warning  `json:"warnings"` // например, что город к этому сайту не применить; nil, если их нет
	CheckedAt *time.Time `json:"checked_at"`
}

// ErrorInfo — описание ошибки из ответа API.
type ErrorInfo struct {
	Code      string  `json:"code"`
	Message   string  `json:"message"`
	PageTitle *string `json:"page_title"`
}

// PricesItem — одна ссылка из /v1/prices: статус "ok" — поля цены, "error" — поле Error.
type PricesItem struct {
	URL       string     `json:"url"`
	Status    string     `json:"status"`
	Price     *float64   `json:"price"`
	OldPrice  *float64   `json:"old_price"`
	Currency  *string    `json:"currency"`
	Stock     string     `json:"stock"`
	Title     *string    `json:"title"`
	Seller    *string    `json:"seller"`
	Source    *string    `json:"source"` // nil, если цены нет
	City      *string    `json:"city"`
	Cost      int        `json:"cost"`     // сколько запросов лимита заняла ссылка: 1, или 2 с применённым городом; 0 у ошибки
	Warnings  []Warning  `json:"warnings"` // предупреждения по этой ссылке; nil, если их нет
	Error     *ErrorInfo `json:"error"`
	CheckedAt *time.Time `json:"checked_at"`
}

// SearchItem — товар на странице поиска или категории; Price — цена из карточки в выдаче.
type SearchItem struct {
	URL      string   `json:"url"`
	Title    *string  `json:"title"`
	Brand    *string  `json:"brand"`
	Price    *float64 `json:"price"`
	OldPrice *float64 `json:"old_price"`
	Currency *string  `json:"currency"`
	Stock    string   `json:"stock"`
	Rating   *float64 `json:"rating"`
	Reviews  *int     `json:"reviews"`
	Seller   *string  `json:"seller"`
}

// SearchResult — ответ /v1/search: страница результатов поиска магазина.
type SearchResult struct {
	Site      string       `json:"site"`
	Query     string       `json:"query"`
	Page      int          `json:"page"`
	City      *string      `json:"city"`
	Total     *int         `json:"total"`
	Items     []SearchItem `json:"items"`
	Cost      int          `json:"cost"`     // запросов лимита: 1 за каждые 10 товаров страницы, вдвое больше с применённым городом
	Warnings  []Warning    `json:"warnings"` // например, что город к этому сайту не применить или что показана страница бренда (WarningBrandPage); nil, если их нет
	CheckedAt *time.Time   `json:"checked_at"`
}

// CategoryResult — ответ /v1/category: страница товаров категории.
type CategoryResult struct {
	Site      string       `json:"site"`
	URL       string       `json:"url"`
	Page      int          `json:"page"`
	City      *string      `json:"city"`
	Total     *int         `json:"total"`
	Items     []SearchItem `json:"items"`
	Cost      int          `json:"cost"`     // запросов лимита: 1 за каждые 10 товаров страницы, вдвое больше с применённым городом
	Warnings  []Warning    `json:"warnings"` // например, что город к этому сайту не применить; nil, если их нет
	CheckedAt *time.Time   `json:"checked_at"`
}

// Sites — ответ /v1/sites: где работают поиск и категории, ключи городов.
type Sites struct {
	Categories []string `json:"categories"`
	Search     []string `json:"search"`
	Cities     []struct {
		Key  string `json:"key"`
		Name string `json:"name"`
	} `json:"cities"`
	CitySites []string `json:"city_sites"`
}

// Account — ответ /v1/account: тариф и остаток лимита.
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

// Error — ошибка API (ответ 4xx/5xx) или не удалось получить ответ.
type Error struct {
	Status  int    // HTTP-код ответа; 0, если ответа не было
	Code    string // код ошибки API: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, no_details, timeout...
	Message string
	Body    []byte // ответ с ошибкой как есть
	// PageTitle — при 422 от Price, Details и Product (страница не загрузилась, защита от ботов, нет такой
	// страницы): заголовок загруженной страницы, если он есть — видно, что пришло вместо товара.
	PageTitle *string
	// PartialResults — при таймауте Prices: готовые ссылки (ok или error).
	PartialResults []PricesItem
	err            error
}

// Error возвращает текст ошибки.
func (e *Error) Error() string { return e.Message }

// Unwrap возвращает исходную ошибку (сетевую и т. п.).
func (e *Error) Unwrap() error { return e.err }

// IsTimeout сообщает, что общий таймаут истёк, а страница ещё грузилась.
func (e *Error) IsTimeout() bool { return e.Code == "timeout" }

// Options — настройки клиента; нулевое значение подходит.
type Options struct {
	BaseURL    string        // адрес API; DefaultBaseURL, если пусто
	Timeout    time.Duration // сколько всего длится вызов, с ожиданием и повторами; 5 минут, если 0
	Wait       int           // сколько секунд сервер держит один запрос, ожидая страницу, 0..120; 60, если 0
	RetryDelay time.Duration // пауза перед повтором, если API не сказал, сколько ждать; 5 с, если 0
	HTTPClient *http.Client  // HTTP-клиент; http.DefaultClient, если nil

	sleep func(ctx context.Context, d time.Duration) error // пауза; подменяется в тестах
	now   func() time.Time                                 // часы; подменяются в тестах
}

// Client — клиент PriceAPI. Можно использовать из нескольких горутин.
type Client struct {
	apiKey string
	o      Options
}

// New создаёт клиент с ключом из кабинета https://priceapi.ru/cabinet/keys (pa_...).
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

// PriceOptions — параметры Price и Prices.
type PriceOptions struct {
	MaxAge int // сколько секунд сохранённый ответ считается свежим (300..604800); 0 — как на сервере
	// City — ключ города, см. Sites. Работает только на сайтах из Sites.CitySites; на остальных ответ — без города,
	// с предупреждением в Warnings. Цена для города, отличного от города сайта по умолчанию, стоит 2 запроса.
	// На urltoprice.com городов нет.
	City    string
	Timeout time.Duration // сколько всего ждать этот вызов; 0 — Timeout клиента
}

// ListOptions — параметры Search и Category.
type ListOptions struct {
	Page   int // номер страницы, 1..50
	MaxAge int // сколько секунд сохранённая страница считается свежей (60..3600)
	// City — ключ города; работает только на сайтах из Sites.CitySites, на остальных — предупреждение в Warnings.
	// С применённым городом страница стоит вдвое больше. На urltoprice.com городов нет.
	City    string
	Timeout time.Duration
}

// Price возвращает цену, наличие, название и продавца товара по ссылке на его страницу (POST /v1/price).
// Тратит 1 запрос, или 2 за цену с применённым городом; сколько потрачено — в Cost. Если страница загрузилась, а цены на ней нет («цена по запросу»), это обычный ответ:
// Price = nil, PriceError говорит почему, остальное — что нашлось; лимит он не тратит. Страница, которая не
// загрузилась или не товар (not_loaded, invalid_page, not_found...), — *Error со Status 422.
func (c *Client) Price(ctx context.Context, url string, opt *PriceOptions) (*Price, error) {
	return productPage[Price](ctx, c, "/v1/price", url, opt)
}

// Details возвращает описание товара по ссылке (POST /v1/details): фото, текст, бренд, артикулы, категории,
// характеристики, таблицы размеров, размеры и цвета с ценой и наличием, предложения других продавцов.
// Та же загрузка страницы, что и для цены: после Price той же ссылки ответ приходит сразу. Тратит 1 запрос (Cost).
// Страница загрузилась, а описания нет — обычный ответ: DetailsError говорит почему (no_details), в Details —
// то немногое, что нашлось, или nil; лимит не тратит, Cost = 0.
func (c *Client) Details(ctx context.Context, url string, opt *PriceOptions) (*DetailsResult, error) {
	return productPage[DetailsResult](ctx, c, "/v1/details", url, opt)
}

// Product возвращает цену и описание товара одним ответом (POST /v1/product). Тратит запросы цены (1, или 2
// с применённым городом) и 1 за описание, каждое — только если оно есть; сколько потрачено — в Cost. Если цены нет, а описание есть, Price = nil и PriceError
// говорит почему; нет ни того, ни другого — тоже ответ: Price и Details nil, PriceError с причиной (лимит не тратит).
func (c *Client) Product(ctx context.Context, url string, opt *PriceOptions) (*Product, error) {
	return productPage[Product](ctx, c, "/v1/product", url, opt)
}

// productPage — один запрос по ссылке на товар: /v1/price, /v1/details или /v1/product.
func productPage[T any](ctx context.Context, c *Client, path, url string, opt *PriceOptions) (*T, error) {
	if opt == nil {
		opt = &PriceOptions{}
	}
	var p T
	err := c.send(ctx, http.MethodPost, path, func(wait int) any {
		return map[string]any{"url": url, "wait": wait, "max_age": omit(opt.MaxAge), "city": omitS(opt.City)}
	}, c.deadline(opt.Timeout), &p)
	if err != nil {
		var page *pageRead
		if !errors.As(err, &page) {
			return nil, err
		}
		// страница загрузилась без цены (или описания): 422 с тем, что нашлось, — это ответ, причина в PriceError
		if err := json.Unmarshal(page.text, &p); err != nil {
			return nil, &Error{Status: 422, Code: "invalid_answer", Message: "PriceAPI: ответ — не тот JSON, что ожидался: " + short(page.text), Body: page.text, err: err}
		}
		switch r := any(&p).(type) {
		case *Price:
			if r.PriceError == nil {
				r.PriceError = page.info
			}
		case *Product:
			if r.PriceError == nil {
				r.PriceError = page.info
			}
		case *DetailsResult:
			r.DetailsError = page.info
		}
	}
	return &p, nil
}

// pageRead — 422 о странице товара, которая загрузилась без цены или описания: не ошибка, а ответ.
type pageRead struct {
	text []byte
	info *ErrorInfo
}

func (p *pageRead) Error() string { return "page read without a price" }

// isProductPath — запрос по ссылке на товар.
func isProductPath(path string) bool {
	return path == "/v1/price" || path == "/v1/details" || path == "/v1/product"
}

// Prices возвращает цены по многим ссылкам (POST /v1/prices, частями по 100). Ждёт, пока не останется
// ссылок в статусе pending, повторяя запрос только для них. Ссылка со статусом ok тратит 1 запрос (2 с применённым
// городом, PricesItem.Cost). Каждая ссылка возвращается один раз, со статусом
// ok или error, в порядке запроса (URL — нормализованная ссылка). При таймауте готовые — в Error.PartialResults.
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
				// подставляем готовые ответы на место ссылок, которые ждали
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
					Message: fmt.Sprintf("PriceAPI: страниц ещё загружалось, когда истёк таймаут: %d", len(pending))}
			}
		}
		result = append(result, order...)
	}
	return result, nil
}

// Search возвращает страницу результатов поиска магазина (POST /v1/search); site — домен, например wildberries.ru.
// Тратит 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (Cost).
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

// Category возвращает страницу товаров категории магазина по её ссылке (POST /v1/category).
// Тратит 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (Cost).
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

// Sites возвращает сайты, где работают поиск и категории, и ключи городов (GET /v1/sites). Не тратит лимит.
func (c *Client) Sites(ctx context.Context) (*Sites, error) {
	var s Sites
	if err := c.send(ctx, http.MethodGet, "/v1/sites", nil, c.deadline(0), &s); err != nil {
		return nil, err
	}
	return &s, nil
}

// Account возвращает тариф и сколько ответов осталось в этом месяце (GET /v1/account). Не тратит лимит.
func (c *Client) Account(ctx context.Context) (*Account, error) {
	var a Account
	if err := c.send(ctx, http.MethodGet, "/v1/account", nil, c.deadline(0), &a); err != nil {
		return nil, err
	}
	return &a, nil
}

// omit убирает нулевое число из тела запроса.
func omit(v int) any {
	if v == 0 {
		return nil
	}
	return v
}

// omitS убирает пустую строку из тела запроса.
func omitS(v string) any {
	if v == "" {
		return nil
	}
	return v
}

// seconds переводит секунды в time.Duration.
func seconds(s float64) time.Duration { return time.Duration(s * float64(time.Second)) }

// deadline — момент, после которого ждать больше нельзя.
func (c *Client) deadline(timeout time.Duration) time.Time {
	if timeout <= 0 {
		timeout = c.o.Timeout
	}
	return c.o.now().Add(timeout)
}

// pause спит, если пауза не выйдет за срок; иначе возвращает false.
func (c *Client) pause(ctx context.Context, d time.Duration, deadline time.Time) (bool, error) {
	if d < 0 {
		d = 0
	}
	if !c.o.now().Add(d).Before(deadline) {
		return false, nil
	}
	return true, c.o.sleep(ctx, d)
}

// backoff — растущая пауза после сбоя: 5, 10, 20, 30 секунд.
func (c *Client) backoff(failures int) time.Duration {
	d := float64(c.o.RetryDelay) * math.Pow(2, float64(min(failures-1, 5)))
	return time.Duration(math.Min(d, float64(30*time.Second)))
}

// send — один вызов API со всем ожиданием: 202 — пауза retry_after и тот же запрос; 429 rate_limited,
// 5xx и сетевой сбой — пауза и повтор; 200 — разобранный JSON в out; всё остальное — *Error.
func (c *Client) send(ctx context.Context, method, path string, makeBody func(wait int) any, deadline time.Time, out any) error {
	failures := 0
	for {
		left := deadline.Sub(c.o.now())
		if left <= 0 {
			return &Error{Code: "timeout", Message: "PriceAPI: истёк таймаут"}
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
			// сетевой сбой или зависшее соединение: повтор с растущей паузой
			failures++
			ok, perr := c.pause(ctx, c.backoff(failures), deadline)
			if perr != nil {
				return perr
			}
			if !ok {
				return &Error{Code: "timeout", Message: "PriceAPI: нет ответа до истечения таймаута: " + err.Error(), err: err}
			}
			continue
		}

		status := resp.StatusCode
		if status == http.StatusOK {
			if err := json.Unmarshal(text, out); err != nil {
				return &Error{Status: 200, Code: "invalid_answer", Message: "PriceAPI: ответ — не тот JSON, что ожидался: " + short(text), Body: text, err: err}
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

		// 422 о странице товара, которая загрузилась без цены или описания (в ответе есть title): это ответ
		if status == http.StatusUnprocessableEntity && isProductPath(path) {
			var keys map[string]json.RawMessage
			if json.Unmarshal(text, &keys) == nil {
				if _, ok := keys["title"]; ok {
					return &pageRead{text: text, info: answer.Error}
				}
			}
		}

		if status == http.StatusAccepted {
			// страница ещё грузится: ждём, сколько сказал API, и повторяем тот же запрос
			pause := c.o.RetryDelay
			if retryAfter != nil {
				pause = *retryAfter
			}
			ok, err := c.pause(ctx, pause, deadline)
			if err != nil {
				return err
			}
			if !ok {
				return &Error{Code: "timeout", Message: "PriceAPI: страница ещё загружалась, когда истёк таймаут"}
			}
			continue
		}

		if status == http.StatusTooManyRequests && info.Code == "rate_limited" || status >= 500 {
			// лимит в минуту или временная ошибка сервера: пауза и повтор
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

// makeError — ошибка по ответу; для 422 товара — с заголовком загруженной страницы.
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
	if status == http.StatusUnprocessableEntity && isProductPath(path) {
		e.PageTitle = info.PageTitle
	}
	return e
}

// short — начало длинного ответа для сообщения об ошибке.
func short(b []byte) string {
	s := string(b)
	if len([]rune(s)) > 300 {
		return string([]rune(s)[:300]) + "..."
	}
	return s
}

// AsError достаёт *Error из err, если он там есть.
func AsError(err error) (*Error, bool) {
	var e *Error
	ok := errors.As(err, &e)
	return e, ok
}
