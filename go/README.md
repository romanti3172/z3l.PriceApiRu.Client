# Клиент PriceAPI для Go

Цена, наличие, фото и характеристики товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Go 1.22+, только стандартная библиотека.

## Установка

```
go get github.com/romanti3172/z3l.PriceApiRu.Client/go
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо ошибка `*priceapi.Error`.

```go
package main

import (
	"context"
	"fmt"
	"time"

	priceapi "github.com/romanti3172/z3l.PriceApiRu.Client/go"
)

func main() {
	api := priceapi.New("pa_ваш_ключ", &priceapi.Options{Timeout: 3 * time.Minute})

	p, err := api.Price(context.Background(), "https://www.wildberries.ru/catalog/1859943327/detail.aspx", nil)
	if e, ok := priceapi.AsError(err); ok {
		switch {
		case e.IsTimeout():
			fmt.Println("страница не успела загрузиться — повторите позже")
		case e.Status == 422: // no_price, not_loaded...: что нашлось на странице — в e.Partial
			fmt.Println("нет цены:", e.Code)
		default: // 401 invalid_key, 402 no_subscription, 429 quota_exceeded...
			fmt.Println(e)
		}
		return
	} else if err != nil {
		panic(err) // отмена контекста
	}
	if p.Price != nil {
		fmt.Println(*p.Title, *p.Price, *p.Currency, p.Stock)
	}
}
```

Поля, которые API может вернуть как `null`, — указатели.

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы.

```go
items, err := api.Prices(ctx, []string{"https://...", "https://..."}, nil)
for _, it := range items {
	if it.Status == "ok" {
		fmt.Println(it.URL, *it.Price)
	} else {
		fmt.Println(it.URL, it.Error.Code)
	}
}
```

Если таймаут истёк, а часть страниц ещё грузится, клиент возвращает ошибку с `IsTimeout()`.
Готовые ссылки лежат в `e.PartialResults`.

## Поиск, категории, лимит

```go
found, err := api.Search(ctx, "wildberries.ru", "ноутбук", &priceapi.ListOptions{Page: 1})
category, err := api.Category(ctx, "https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/", nil)
account, err := api.Account(ctx) // account.RequestsLeft
sites, err := api.Sites(ctx)
```

Город: `&priceapi.PriceOptions{City: "spb"}`.

## Настройки

`priceapi.Options`: `BaseURL` (по умолчанию `https://priceapi.ru`), `Timeout` (5 минут), `Wait` (60 с,
сколько сервер держит один запрос), `RetryDelay` (5 с), `HTTPClient`.

## Тесты

```
go test ./...
```

Тесты работают на локальном `httptest`-сервере, к priceapi.ru не обращаются.
