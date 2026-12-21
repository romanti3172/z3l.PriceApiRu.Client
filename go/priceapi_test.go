package priceapi

// Тесты на локальном httptest-сервере: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.
// Запуск: go test ./...

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"reflect"
	"sync"
	"testing"
	"time"
)

const testURL = "https://shop.example.ru/product/1"

var priceJSON = map[string]any{
	"url": testURL, "price": 12990.0, "old_price": 15990, "currency": "RUB", "stock": "in_stock",
	"title": "Phone", "seller": "Acme Store",
	"source": "jsonld", "city": nil, "checked_at": "2026-10-31T20:15:04Z",
}

// answer — поддельный ответ сервера.
type answer struct {
	status     int
	body       any
	retryAfter int
	drop       bool // закрыть соединение без ответа
}

// request — записанный запрос клиента.
type request struct {
	method, path, auth string
	body               map[string]any
}

// fake — поддельный API: очередь ответов, записанные запросы, поддельные часы.
type fake struct {
	t        *testing.T
	mu       sync.Mutex
	answers  []answer
	requests []request
	pauses   []time.Duration
	now      time.Time
	server   *httptest.Server
}

// newFake запускает поддельный API на httptest-сервере.
func newFake(t *testing.T) *fake {
	f := &fake{t: t, now: time.Date(2026, 12, 19, 0, 0, 0, 0, time.UTC)}
	f.server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		f.mu.Lock()
		defer f.mu.Unlock()
		raw, _ := io.ReadAll(r.Body)
		var body map[string]any
		_ = json.Unmarshal(raw, &body)
		f.requests = append(f.requests, request{r.Method, r.URL.Path, r.Header.Get("Authorization"), body})
		if len(f.answers) == 0 {
			t.Error("поддельные ответы кончились")
			w.WriteHeader(500)
			return
		}
		a := f.answers[0]
		f.answers = f.answers[1:]
		if a.drop {
			conn, _, _ := w.(http.Hijacker).Hijack()
			conn.Close()
			return
		}
		if a.retryAfter > 0 {
			w.Header().Set("Retry-After", fmt.Sprint(a.retryAfter))
		}
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(a.status)
		_ = json.NewEncoder(w).Encode(a.body)
	}))
	t.Cleanup(f.server.Close)
	return f
}

// add добавляет ответ в очередь.
func (f *fake) add(status int, body any, retryAfter int) {
	f.answers = append(f.answers, answer{status: status, body: body, retryAfter: retryAfter})
}

// client — клиент, который ходит в поддельный API и спит по поддельным часам.
func (f *fake) client(timeout time.Duration) *Client {
	return New("pa_test", &Options{
		BaseURL: f.server.URL,
		Timeout: timeout,
		sleep: func(_ context.Context, d time.Duration) error {
			f.pauses = append(f.pauses, d)
			f.now = f.now.Add(d)
			return nil
		},
		now: func() time.Time { return f.now },
	})
}

// secs переводит секунды в список time.Duration.
func secs(s ...int) []time.Duration {
	var r []time.Duration
	for _, x := range s {
		r = append(r, time.Duration(x)*time.Second)
	}
	return r
}

// TestPriceWaitsForPendingAndRepeatsTheSameRequest проверяет: цена: ждёт pending и повторяет тот же запрос.
func TestPriceWaitsForPendingAndRepeatsTheSameRequest(t *testing.T) {
	f := newFake(t)
	f.add(202, map[string]any{"url": testURL, "status": "pending", "retry_after": 7}, 7)
	f.add(202, map[string]any{"url": testURL, "status": "pending", "retry_after": 3}, 3)
	f.add(200, priceJSON, 0)

	p, err := f.client(0).Price(context.Background(), testURL, &PriceOptions{City: "spb"})
	if err != nil {
		t.Fatal(err)
	}
	if *p.Price != 12990 || *p.OldPrice != 15990 || *p.Currency != "RUB" || p.Stock != StockInStock ||
		*p.Seller != "Acme Store" || p.CheckedAt.Hour() != 20 {
		t.Fatalf("fields: %+v", p)
	}
	if !reflect.DeepEqual(f.pauses, secs(7, 3)) {
		t.Fatalf("pauses %v", f.pauses)
	}
	if len(f.requests) != 3 {
		t.Fatalf("requests %d", len(f.requests))
	}
	for _, r := range f.requests {
		want := map[string]any{"url": testURL, "wait": 60.0, "city": "spb"}
		if r.method != "POST" || r.path != "/v1/price" || r.auth != "Bearer pa_test" || !reflect.DeepEqual(r.body, want) {
			t.Fatalf("request %+v", r)
		}
	}
}

// TestPendingPastTheTimeoutIsATimeout проверяет: pending дольше таймаута — ошибка timeout.
func TestPendingPastTheTimeoutIsATimeout(t *testing.T) {
	f := newFake(t)
	for i := 0; i < 10; i++ {
		f.add(202, map[string]any{"status": "pending", "retry_after": 10}, 10)
	}
	_, err := f.client(25*time.Second).Price(context.Background(), testURL, nil)
	if e, ok := AsError(err); !ok || !e.IsTimeout() {
		t.Fatalf("err %v", err)
	}
	if len(f.requests) != 3 {
		t.Fatalf("requests %d", len(f.requests))
	}
}

// TestNoPriceIsAnAnswerWithPriceError проверяет: нет цены — обычный ответ, Price nil, причина в PriceError.
func TestNoPriceIsAnAnswerWithPriceError(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"url": testURL, "price": nil, "stock": "in_stock", "title": "Price on request",
		"seller": nil,
		"error":  map[string]any{"code": "no_price", "message": "No price", "page_title": "Price on request"}}, 0)
	p, err := f.client(0).Price(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if p.Price != nil || p.PriceError == nil || p.PriceError.Code != "no_price" || *p.PriceError.PageTitle != "Price on request" ||
		*p.Title != "Price on request" || p.Stock != StockInStock {
		t.Fatalf("answer %#v", p)
	}
	if len(f.requests) != 1 {
		t.Fatalf("requests %d", len(f.requests))
	}
}

// TestPageNotLoadedIsAnError проверяет: страница не загрузилась — *Error 422 с заголовком страницы.
func TestPageNotLoadedIsAnError(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"url": testURL,
		"error": map[string]any{"code": "invalid_page", "message": "Bot protection", "page_title": "Just a moment..."}}, 0)
	_, err := f.client(0).Price(context.Background(), testURL, nil)
	e, ok := AsError(err)
	if !ok || e.Status != 422 || e.Code != "invalid_page" || e.PageTitle == nil || *e.PageTitle != "Just a moment..." {
		t.Fatalf("err %#v", err)
	}
}

// TestPriceWithAPriceHasNoPriceError проверяет: ответ с ценой — без PriceError.
func TestPriceWithAPriceHasNoPriceError(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "price": 100, "currency": "RUB", "stock": "in_stock", "title": "Phone"}, 0)
	p, err := f.client(0).Price(context.Background(), testURL, nil)
	if err != nil || p.PriceError != nil {
		t.Fatalf("%v %#v", err, p)
	}
}

// TestPriceReadsReservedStock проверяет: наличие reserved — единственный экземпляр зарезервирован.
func TestPriceReadsReservedStock(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "price": 100, "currency": "RUB", "stock": "reserved", "title": "Bag"}, 0)
	p, err := f.client(0).Price(context.Background(), testURL, nil)
	if err != nil || p.Stock != StockReserved {
		t.Fatalf("%v %#v", err, p)
	}
}

// TestDetailsReadsVariantsAndOffers проверяет: описание — размеры, предложения, таблицы; POST /v1/details.
func TestDetailsReadsVariantsAndOffers(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "title": "Dress", "seller": "Shop", "currency": "RUB",
		"details": map[string]any{"image": "https://i/1.jpg", "brand": "Acme", "sku": "A1", "rating": 4.7, "reviews": 55, "categories": []any{"Women", "Dresses"},
			"specs":  []any{map[string]any{"name": "Material", "value": "Cotton"}},
			"tables": []any{map[string]any{"title": "Sizes", "columns": []any{"RU", "INT"}, "rows": []any{[]any{"48", "M"}}}},
			"variants": []any{map[string]any{"url": nil, "color": "Red", "size": "48", "size_alt": "M", "current": true,
				"price": 1990, "old_price": 2990, "stock": "offline_only", "quantity": 3, "image": nil,
				"specs": []any{map[string]any{"name": "Масса, кг", "value": "8.7"}}}},
			"offers": []any{map[string]any{"url": testURL + "?seller=2", "seller": "Other", "current": false, "price": 2100,
				"old_price": nil, "stock": "in_stock", "quantity": nil}}},
		"city": "moscow", "checked_at": "2026-12-20T10:00:00Z"}, 0)
	d, err := f.client(0).Details(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if len(f.requests) != 1 || f.requests[0].path != "/v1/details" {
		t.Fatalf("requests %+v", f.requests)
	}
	if *d.Title != "Dress" || *d.Seller != "Shop" || *d.Details.Brand != "Acme" || d.Details.Tables[0].Rows[0][1] != "M" ||
		*d.Details.Rating != 4.7 || *d.Details.Reviews != 55 {
		t.Fatalf("fields %+v", d)
	}
	v := d.Details.Variants[0]
	if !v.Current || *v.SizeAlt != "M" || *v.Price != 1990 || v.Stock != StockOfflineOnly || *v.Quantity != 3 || v.URL != nil || len(v.Specs) != 1 || v.Specs[0].Value != "8.7" {
		t.Fatalf("variant %+v", v)
	}
	o := d.Details.Offers[0]
	if *o.Seller != "Other" || o.Current || *o.Price != 2100 || o.Quantity != nil {
		t.Fatalf("offer %+v", o)
	}
}

// TestNoDetailsIsAnAnswerWithoutDetails проверяет: нет описания — обычный ответ с Details = nil.
func TestNoDetailsIsAnAnswerWithoutDetails(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"url": testURL, "currency": "RUB", "title": "Phone", "seller": nil, "details": nil,
		"error": map[string]any{"code": "no_details", "message": "No description"}}, 0)
	d, err := f.client(0).Details(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if *d.Title != "Phone" || d.Details != nil || d.DetailsError == nil || d.DetailsError.Code != "no_details" || d.Cost != 0 {
		t.Fatalf("answer %#v", d)
	}
}

// TestNoDetailsKeepsWhatWasFound проверяет: без описания страница может нести немногое найденное — категории, артикул.
func TestNoDetailsKeepsWhatWasFound(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"url": testURL, "currency": nil, "title": "Phone", "seller": nil,
		"details": map[string]any{"image": nil, "sku": "A-1", "categories": []any{"Phones"}, "specs": nil},
		"error":   map[string]any{"code": "no_details", "message": "No description"}}, 0)
	d, err := f.client(0).Details(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if d.Details == nil || *d.Details.SKU != "A-1" || !reflect.DeepEqual(d.Details.Categories, []string{"Phones"}) ||
		d.DetailsError == nil || d.DetailsError.Code != "no_details" {
		t.Fatalf("answer %#v", d)
	}
}

// TestPriceReadsCostAndWarnings проверяет: цена с городом — Cost 2; город, которого у сайта нет, — предупреждение, не ошибка.
func TestPriceReadsCostAndWarnings(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "price": 100, "currency": "RUB", "stock": "in_stock", "title": "Phone",
		"source": "site", "city": "spb", "cost": 2}, 0)
	f.add(200, map[string]any{"url": testURL, "price": 100, "currency": "RUB", "stock": "in_stock", "title": "Phone",
		"source": "site", "city": nil, "cost": 1,
		"warnings": []any{map[string]any{"code": "city_not_supported", "message": "The city parameter is not supported"}}}, 0)
	c := f.client(0)
	spb, err := c.Price(context.Background(), testURL, &PriceOptions{City: "spb"})
	if err != nil {
		t.Fatal(err)
	}
	other, err := c.Price(context.Background(), testURL, &PriceOptions{City: "spb"})
	if err != nil {
		t.Fatal(err)
	}
	if spb.Cost != 2 || spb.Warnings != nil || *spb.Source != "site" {
		t.Fatalf("spb %+v", spb)
	}
	if other.Cost != 1 || len(other.Warnings) != 1 || other.Warnings[0].Code != WarningCityNotSupported {
		t.Fatalf("other %+v", other)
	}
}

// TestDetailsSpecsReadKeyNumberAndCode проверяет: характеристики с постоянным ключом несут значение числом или кодом.
func TestDetailsSpecsReadKeyNumberAndCode(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "currency": "RUB", "title": "Car", "seller": nil,
		"details": map[string]any{"specs": []any{
			map[string]any{"name": "Пробег", "value": "64 300 км", "key": "mileage", "number": 64300},
			map[string]any{"name": "Коробка", "value": "автоматическая", "key": "transmission", "code": "at"},
			map[string]any{"name": "Цвет", "value": "белый"}}},
		"city": nil, "cost": 1}, 0)
	d, err := f.client(0).Details(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	sp := d.Details.Specs
	if *sp[0].Key != "mileage" || *sp[0].Number != 64300 || *sp[1].Key != "transmission" || *sp[1].Code != "at" ||
		sp[2].Key != nil || d.DetailsError != nil || d.Cost != 1 {
		t.Fatalf("specs %+v", d)
	}
}

// TestProductWithoutPriceAndDetailsIsAnAnswer проверяет: ни цены, ни описания — ответ Product с PriceError.
func TestProductWithoutPriceAndDetailsIsAnAnswer(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"url": testURL, "price": nil, "currency": nil, "stock": "on_order", "title": "Fan", "seller": nil,
		"details": nil, "error": map[string]any{"code": "no_price", "message": "Price on request"}}, 0)
	p, err := f.client(0).Product(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if p.Price != nil || p.Details != nil || p.Stock != StockOnOrder || p.PriceError == nil || p.PriceError.Code != "no_price" {
		t.Fatalf("answer %#v", p)
	}
}

// TestProductWithoutAPriceHasPriceError проверяет: цена и описание без цены — Price nil и PriceError.
func TestProductWithoutAPriceHasPriceError(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "price": nil, "old_price": nil, "currency": nil, "stock": "unknown", "title": "Machine",
		"seller": nil, "details": map[string]any{"brand": "Acme", "specs": []any{map[string]any{"name": "Power", "value": "5 kW"}}},
		"source": nil, "price_error": map[string]any{"code": "no_price", "message": "Price on request"},
		"checked_at": "2026-12-20T10:00:00Z"}, 0)
	p, err := f.client(0).Product(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if f.requests[0].path != "/v1/product" || p.Price != nil || p.Stock != StockUnknown || p.PriceError == nil ||
		p.PriceError.Code != "no_price" || p.Details.Specs[0].Value != "5 kW" {
		t.Fatalf("product %+v", p)
	}
}

// TestProductReadsPriceAndDetails проверяет: цена и описание одним ответом.
func TestProductReadsPriceAndDetails(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"url": testURL, "price": 12990, "old_price": nil, "currency": "RUB", "stock": "in_transit", "title": "Phone",
		"seller": "Shop", "details": map[string]any{"brand": "Acme"}, "source": "site", "price_error": nil}, 0)
	p, err := f.client(0).Product(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if *p.Price != 12990 || p.Stock != StockInTransit || *p.Seller != "Shop" || *p.Details.Brand != "Acme" || p.PriceError != nil {
		t.Fatalf("product %+v", p)
	}
}

// TestErrorsAreReturnedAtOnce проверяет: ошибки возвращаются сразу, без повторов.
func TestErrorsAreReturnedAtOnce(t *testing.T) {
	for _, c := range []struct {
		status int
		code   string
	}{{401, "invalid_key"}, {402, "no_subscription"}, {400, "invalid_url"}, {429, "quota_exceeded"}} {
		f := newFake(t)
		f.add(c.status, map[string]any{"error": map[string]any{"code": c.code, "message": "m"}}, 0)
		_, err := f.client(0).Price(context.Background(), testURL, nil)
		e, ok := AsError(err)
		if !ok || e.Status != c.status || e.Code != c.code || e.PageTitle != nil {
			t.Fatalf("%s: %v", c.code, err)
		}
		if len(f.requests) != 1 || len(f.pauses) != 0 {
			t.Fatalf("%s retried", c.code)
		}
	}
}

// TestRateLimitServerErrorAndNetworkFailureAreRetried проверяет: лимит в минуту, ошибка сервера и сетевой сбой повторяются.
func TestRateLimitServerErrorAndNetworkFailureAreRetried(t *testing.T) {
	f := newFake(t)
	f.add(429, map[string]any{"error": map[string]any{"code": "rate_limited", "message": "m"}}, 4)
	f.add(503, map[string]any{"error": map[string]any{"code": "unavailable", "message": "m"}}, 6)
	f.answers = append(f.answers, answer{drop: true})
	f.add(200, priceJSON, 0)

	p, err := f.client(0).Price(context.Background(), testURL, nil)
	if err != nil {
		t.Fatal(err)
	}
	if *p.Price != 12990 || len(f.requests) != 4 || !reflect.DeepEqual(f.pauses[:2], secs(4, 6)) {
		t.Fatalf("price %v, requests %d, pauses %v", *p.Price, len(f.requests), f.pauses)
	}
}

// TestPricesRepeatOnlyThePendingURLsAndKeepTheOrder проверяет: пакет: повторяются только ссылки в pending, порядок сохраняется.
func TestPricesRepeatOnlyThePendingURLsAndKeepTheOrder(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"results": []any{
		map[string]any{"url": "https://a.ru/1", "status": "ok", "price": 100, "cost": 1,
			"warnings": []any{map[string]any{"code": "city_not_available", "message": "m"}}},
		map[string]any{"url": "https://b.ru/2", "status": "pending"},
		map[string]any{"url": "https://c.ru/3", "status": "error", "error": map[string]any{"code": "not_loaded", "message": "m"}},
	}, "pending": 1, "retry_after": 10}, 0)
	f.add(200, map[string]any{"results": []any{map[string]any{"url": "https://b.ru/2", "status": "ok", "price": 200}}, "pending": 0, "retry_after": nil}, 0)

	items, err := f.client(0).Prices(context.Background(), []string{"https://a.ru/1", "https://b.ru/2", "https://c.ru/3"}, nil)
	if err != nil {
		t.Fatal(err)
	}
	var urls, statuses []string
	for _, it := range items {
		urls = append(urls, it.URL)
		statuses = append(statuses, it.Status)
	}
	if !reflect.DeepEqual(urls, []string{"https://a.ru/1", "https://b.ru/2", "https://c.ru/3"}) ||
		!reflect.DeepEqual(statuses, []string{"ok", "ok", "error"}) || *items[1].Price != 200 || items[2].Error.Code != "not_loaded" ||
		items[0].Cost != 1 || items[0].Warnings[0].Code != WarningCityNotAvailable || items[2].Cost != 0 {
		t.Fatalf("items %+v", items)
	}
	if !reflect.DeepEqual(f.pauses, secs(10)) || !reflect.DeepEqual(f.requests[1].body["urls"], []any{"https://b.ru/2"}) {
		t.Fatalf("pauses %v, second %v", f.pauses, f.requests[1].body)
	}
}

// TestPricesStillPendingAtTheTimeoutGiveTheFinishedOnes проверяет: пакет: при таймауте отдаются готовые ссылки.
func TestPricesStillPendingAtTheTimeoutGiveTheFinishedOnes(t *testing.T) {
	f := newFake(t)
	for i := 0; i < 5; i++ {
		f.add(200, map[string]any{"results": []any{
			map[string]any{"url": "https://a.ru/1", "status": "ok", "price": 1},
			map[string]any{"url": "https://b.ru/2", "status": "pending"},
		}, "pending": 1, "retry_after": 10}, 0)
	}
	_, err := f.client(0).Prices(context.Background(), []string{"https://a.ru/1", "https://b.ru/2"}, &PriceOptions{Timeout: 15 * time.Second})
	e, ok := AsError(err)
	if !ok || !e.IsTimeout() || len(e.PartialResults) != 1 || e.PartialResults[0].URL != "https://a.ru/1" {
		t.Fatalf("err %v", err)
	}
}

// TestPricesAreSentBy100 проверяет: пакет отправляется частями по 100.
func TestPricesAreSentBy100(t *testing.T) {
	f := newFake(t)
	var urls []string
	for i := 0; i < 150; i++ {
		urls = append(urls, fmt.Sprintf("https://a.ru/%d", i))
	}
	for _, part := range [][]string{urls[:100], urls[100:]} {
		var results []any
		for _, u := range part {
			results = append(results, map[string]any{"url": u, "status": "ok", "price": 1})
		}
		f.add(200, map[string]any{"results": results, "pending": 0}, 0)
	}
	items, err := f.client(0).Prices(context.Background(), urls, nil)
	if err != nil {
		t.Fatal(err)
	}
	if len(items) != 150 || items[149].URL != urls[149] || len(f.requests) != 2 {
		t.Fatalf("items %d, requests %d", len(items), len(f.requests))
	}
}

// TestSearchWaitsForPending проверяет: поиск ждёт pending.
func TestSearchWaitsForPending(t *testing.T) {
	f := newFake(t)
	f.add(202, map[string]any{"site": "wildberries.ru", "query": "ноутбук", "page": 1, "status": "pending", "retry_after": 5}, 5)
	f.add(200, map[string]any{"site": "wildberries.ru", "query": "ноутбук", "page": 1, "total": 1000, "cost": 2,
		"warnings": []any{map[string]any{"code": "city_not_available", "message": "m"}},
		"items":    []any{map[string]any{"url": "https://www.wildberries.ru/catalog/1/detail.aspx", "title": "Laptop", "price": 50000}}}, 0)
	r, err := f.client(0).Search(context.Background(), "wildberries.ru", "ноутбук", nil)
	if err != nil {
		t.Fatal(err)
	}
	if *r.Total != 1000 || *r.Items[0].Price != 50000 || len(f.requests) != 2 || f.requests[0].body["query"] != "ноутбук" ||
		r.Cost != 2 || r.Warnings[0].Code != WarningCityNotAvailable {
		t.Fatalf("search %+v", r)
	}
}

// TestSearchReadsBrandPageWarningLinks проверяет: поиск по названию бренда — предупреждение brand_page со ссылками.
func TestSearchReadsBrandPageWarningLinks(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"site": "dns-shop.ru", "query": "casio", "page": 1, "total": 3, "cost": 1,
		"warnings": []any{map[string]any{"code": "brand_page", "message": "m", "links": []any{"https://www.dns-shop.ru/catalog/x/y/?brand=casio"}}},
		"items":    []any{map[string]any{"url": "https://www.dns-shop.ru/product/1/", "title": "Watch", "price": 5000}}}, 0)
	r, err := f.client(0).Search(context.Background(), "dns-shop.ru", "casio", nil)
	if err != nil {
		t.Fatal(err)
	}
	if len(r.Warnings) != 1 || r.Warnings[0].Code != WarningBrandPage ||
		!reflect.DeepEqual(r.Warnings[0].Links, []string{"https://www.dns-shop.ru/catalog/x/y/?brand=casio"}) {
		t.Fatalf("warnings %+v", r.Warnings)
	}
}

// TestCategoryFailureIsAPlainError проверяет: ошибка категории — обычная *Error.
func TestCategoryFailureIsAPlainError(t *testing.T) {
	f := newFake(t)
	f.add(422, map[string]any{"site": "dns-shop.ru", "url": "https://www.dns-shop.ru/catalog/x/", "error": map[string]any{"code": "no_products", "message": "m"}}, 0)
	_, err := f.client(0).Category(context.Background(), "https://www.dns-shop.ru/catalog/x/", nil)
	e, ok := AsError(err)
	if !ok || e.Code != "no_products" || e.PageTitle != nil {
		t.Fatalf("err %v", err)
	}
}

// TestAccount проверяет: аккаунт.
func TestAccount(t *testing.T) {
	f := newFake(t)
	f.add(200, map[string]any{"plan": "trial", "active": true, "requests_left": 990}, 0)
	a, err := f.client(0).Account(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if *a.Plan != "trial" || a.RequestsLeft != 990 || f.requests[0].method != "GET" {
		t.Fatalf("account %+v", a)
	}
}
