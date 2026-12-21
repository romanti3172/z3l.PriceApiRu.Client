"""Тесты на подменённом HTTP: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.

Запуск из папки python: python -m unittest discover -s tests
"""

import json
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from priceapiru import PageError, PendingTimeout, PriceApiClient, PriceApiError, Stock, WarningCode  # noqa: E402

URL = "https://shop.example.ru/product/1"
PRICE = {
    "url": URL, "price": 12990.0, "old_price": 15990, "currency": "RUB", "stock": "in_stock",
    "title": "Phone", "seller": "Acme Store",
    "source": "jsonld", "city": None, "checked_at": "2026-10-31T20:15:04Z",
}


class Fake:
    """Поддельный HTTP: очередь ответов (код 0 — сетевой сбой), записанные запросы, поддельные часы."""

    def __init__(self):
        self.answers = []
        self.requests = []
        self.now = 0.0
        self.pauses = []

    def add(self, status, body, retry_after=None):
        self.answers.append((status, body, retry_after))

    def transport(self, method, url, headers, body, timeout):
        self.requests.append((method, url, headers, json.loads(body) if body else None))
        status, answer, retry_after = self.answers.pop(0)
        if status == 0:
            raise ConnectionResetError("connection reset")
        response_headers = {"content-type": "application/json"}
        if retry_after is not None:
            response_headers["retry-after"] = str(retry_after)
        return status, response_headers, json.dumps(answer).encode("utf-8")

    def sleep(self, seconds):
        self.pauses.append(seconds)
        self.now += seconds

    def client(self, timeout=300):
        return PriceApiClient("pa_test", timeout=timeout, transport=self.transport, sleep=self.sleep, clock=lambda: self.now)


class ClientTests(unittest.TestCase):
    """Поведение клиента на поддельных ответах API."""

    def setUp(self):
        self.fake = Fake()

    def test_price_waits_for_pending_and_repeats_the_same_request(self):
        """Цена: ждёт pending и повторяет тот же запрос."""
        self.fake.add(202, {"url": URL, "status": "pending", "retry_after": 7}, 7)
        self.fake.add(202, {"url": URL, "status": "pending", "retry_after": 3}, 3)
        self.fake.add(200, PRICE)

        price = self.fake.client().price(URL, city="spb")

        self.assertEqual(price.price, 12990)
        self.assertEqual(price.old_price, 15990)
        self.assertEqual(price.currency, "RUB")
        self.assertEqual(price.stock, Stock.IN_STOCK)
        self.assertEqual(price.seller, "Acme Store")
        self.assertFalse(hasattr(price, "in_stock"))
        self.assertFalse(hasattr(price, "details"))
        self.assertEqual(self.fake.pauses, [7, 3])
        self.assertEqual(len(self.fake.requests), 3)
        for method, url, headers, body in self.fake.requests:
            self.assertEqual(method, "POST")
            self.assertTrue(url.endswith("/v1/price"))
            self.assertEqual(headers["Authorization"], "Bearer pa_test")
            self.assertEqual(body, {"url": URL, "wait": 60, "city": "spb"})

    def test_pending_past_the_timeout_raises(self):
        """Pending дольше таймаута — ошибка timeout."""
        for _ in range(10):
            self.fake.add(202, {"status": "pending", "retry_after": 10}, 10)
        with self.assertRaises(PendingTimeout) as e:
            self.fake.client(timeout=25).price(URL)
        self.assertEqual(e.exception.code, "timeout")
        self.assertEqual(len(self.fake.requests), 3)

    def test_no_price_is_an_answer_with_price_error(self):
        """Нет цены — обычный ответ: price None, причина в price_error, остальное — что нашлось на странице."""
        self.fake.add(422, {"url": URL, "price": None, "stock": "in_stock", "title": "Price on request",
                            "seller": None,
                            "error": {"code": "no_price", "message": "No price", "page_title": "Price on request"}})
        p = self.fake.client().price(URL)
        self.assertIsNone(p.price)
        self.assertEqual(p.price_error.code, "no_price")
        self.assertEqual(p.price_error.page_title, "Price on request")
        self.assertEqual(p.title, "Price on request")
        self.assertEqual(p.stock, Stock.IN_STOCK)
        self.assertEqual(len(self.fake.requests), 1)

    def test_price_reads_reserved_stock(self):
        """Наличие reserved: единственный экземпляр зарезервирован."""
        self.fake.add(200, dict(PRICE, stock="reserved"))
        self.assertEqual(self.fake.client().price(URL).stock, Stock.RESERVED)

    def test_page_not_loaded_is_a_page_error(self):
        """Страница не загрузилась — PageError с заголовком того, что пришло."""
        self.fake.add(422, {"url": URL, "error": {"code": "invalid_page", "message": "Bot protection", "page_title": "Just a moment..."}})
        with self.assertRaises(PageError) as e:
            self.fake.client().price(URL)
        self.assertEqual(e.exception.status, 422)
        self.assertEqual(e.exception.code, "invalid_page")
        self.assertEqual(e.exception.page_title, "Just a moment...")
        self.assertFalse(hasattr(e.exception, "partial"))

    def test_details_reads_variants_and_offers(self):
        """Описание: размеры, предложения, таблицы; запрос — POST /v1/details."""
        self.fake.add(200, {
            "url": URL, "title": "Dress", "seller": "Shop", "currency": "RUB",
            "details": {"image": "https://i/1.jpg", "images": ["https://i/1.jpg"], "description": "Text", "brand": "Acme",
                        "mpn": None, "sku": "A1", "rating": 4.7, "reviews": 55, "categories": ["Women", "Dresses"],
                        "specs": [{"name": "Material", "value": "Cotton"}],
                        "tables": [{"title": "Sizes", "columns": ["RU", "INT"], "rows": [["48", "M"]]}],
                        "variants": [{"url": None, "color": "Red", "size": "48", "size_alt": "M", "current": True, "price": 1990,
                                      "old_price": 2990, "stock": "offline_only", "quantity": 3, "image": None,
                                      "specs": [{"name": "Масса, кг", "value": "8.7"}]}],
                        "offers": [{"url": URL + "?seller=2", "seller": "Other", "current": False, "price": 2100,
                                    "old_price": None, "stock": "in_stock", "quantity": None}]},
            "city": "moscow", "checked_at": "2026-12-20T10:00:00Z"})

        d = self.fake.client().details(URL)

        self.assertTrue(self.fake.requests[0][1].endswith("/v1/details"))
        self.assertEqual(d.title, "Dress")
        self.assertEqual(d.seller, "Shop")
        self.assertEqual(d.details.brand, "Acme")
        self.assertEqual(d.details.specs[0].value, "Cotton")
        self.assertEqual(d.details.rating, 4.7)
        self.assertEqual(d.details.reviews, 55)
        self.assertEqual(d.details.tables[0].rows[0][1], "M")
        v = d.details.variants[0]
        self.assertTrue(v.current)
        self.assertEqual(v.size_alt, "M")
        self.assertEqual(v.specs[0].value, "8.7")
        self.assertEqual(v.price, 1990)
        self.assertEqual(v.stock, Stock.OFFLINE_ONLY)
        self.assertEqual(v.quantity, 3)
        o = d.details.offers[0]
        self.assertEqual(o.seller, "Other")
        self.assertFalse(o.current)
        self.assertEqual(o.price, 2100)

    def test_details_no_details_is_an_answer_without_details(self):
        """Страница без описания — обычный ответ с details None."""
        self.fake.add(422, {"url": URL, "currency": "RUB", "title": "Phone", "seller": None, "details": None, "city": None,
                            "error": {"code": "no_details", "message": "No description"}})
        d = self.fake.client().details(URL)
        self.assertEqual(d.title, "Phone")
        self.assertIsNone(d.details)
        self.assertEqual(d.details_error.code, "no_details")
        self.assertEqual(d.cost, 0)

    def test_details_no_details_keeps_what_was_found(self):
        """Без описания страница может нести немногое найденное: категории, артикул."""
        self.fake.add(422, {"url": URL, "currency": None, "title": "Phone", "seller": None,
                            "details": {"image": None, "sku": "A-1", "categories": ["Phones"], "specs": None, "variants": None, "offers": None},
                            "city": None, "error": {"code": "no_details", "message": "No description"}})
        d = self.fake.client().details(URL)
        self.assertEqual(d.details.categories, ["Phones"])
        self.assertEqual(d.details.sku, "A-1")
        self.assertEqual(d.details_error.code, "no_details")

    def test_price_reads_cost_and_warnings(self):
        """Цена с городом: cost 2; город, которого у сайта нет, — предупреждение, а не ошибка."""
        self.fake.add(200, dict(PRICE, city="spb", cost=2))
        self.fake.add(200, dict(PRICE, cost=1, warnings=[
            {"code": "city_not_supported", "message": "The city parameter is not supported for shop.example.ru"}]))
        spb = self.fake.client().price(URL, city="spb")
        other = self.fake.client().price(URL, city="spb")
        self.assertEqual(spb.cost, 2)
        self.assertIsNone(spb.warnings)
        self.assertEqual(other.cost, 1)
        self.assertEqual([w.code for w in other.warnings], [WarningCode.CITY_NOT_SUPPORTED])

    def test_details_specs_read_key_number_and_code(self):
        """Характеристики с постоянным ключом несут значение числом или кодом."""
        self.fake.add(200, {"url": URL, "currency": "RUB", "title": "Car", "seller": None, "city": None, "cost": 1,
                            "details": {"specs": [{"name": "Пробег", "value": "64 300 км", "key": "mileage", "number": 64300},
                                                  {"name": "Коробка", "value": "автоматическая", "key": "transmission", "code": "at"},
                                                  {"name": "Цвет", "value": "белый"}]}})
        d = self.fake.client().details(URL)
        specs = d.details.specs
        self.assertEqual((specs[0].key, specs[0].number), ("mileage", 64300))
        self.assertEqual((specs[1].key, specs[1].code), ("transmission", "at"))
        self.assertIsNone(specs[2].key)
        self.assertIsNone(d.details_error)
        self.assertEqual(d.cost, 1)

    def test_product_without_price_and_details_is_an_answer(self):
        """Ни цены, ни описания — обычный ответ product с price_error из error."""
        self.fake.add(422, {"url": URL, "price": None, "currency": None, "stock": "on_order", "title": "Fan", "seller": None,
                            "details": None, "city": None, "error": {"code": "no_price", "message": "Price on request"}})
        p = self.fake.client().product(URL)
        self.assertIsNone(p.price)
        self.assertIsNone(p.details)
        self.assertEqual(p.stock, Stock.ON_ORDER)
        self.assertEqual(p.price_error.code, "no_price")

    def test_product_without_a_price_has_price_error_and_details(self):
        """Цена и описание: без цены price None и price_error."""
        self.fake.add(200, {"url": URL, "price": None, "old_price": None, "currency": None, "stock": "unknown", "title": "Machine",
                            "seller": None, "details": {"brand": "Acme", "specs": [{"name": "Power", "value": "5 kW"}]}, "source": None,
                            "price_error": {"code": "no_price", "message": "Price on request"}, "city": None,
                            "checked_at": "2026-12-20T10:00:00Z"})
        p = self.fake.client().product(URL)
        self.assertTrue(self.fake.requests[0][1].endswith("/v1/product"))
        self.assertIsNone(p.price)
        self.assertEqual(p.stock, Stock.UNKNOWN)
        self.assertEqual(p.price_error.code, "no_price")
        self.assertEqual(p.details.specs[0].value, "5 kW")

    def test_product_reads_price_and_details(self):
        """Цена и описание одним ответом."""
        self.fake.add(200, {"url": URL, "price": 12990, "old_price": None, "currency": "RUB", "stock": "in_transit", "title": "Phone",
                            "seller": "Shop", "details": {"brand": "Acme"}, "source": "site", "price_error": None, "city": None,
                            "checked_at": "2026-12-20T10:00:00Z"})
        p = self.fake.client().product(URL)
        self.assertEqual(p.price, 12990)
        self.assertEqual(p.stock, Stock.IN_TRANSIT)
        self.assertEqual(p.seller, "Shop")
        self.assertEqual(p.details.brand, "Acme")
        self.assertIsNone(p.price_error)

    def test_errors_are_raised_at_once(self):
        """Ошибки бросаются сразу, без повторов."""
        for status, code in [(401, "invalid_key"), (402, "no_subscription"), (400, "invalid_url"), (429, "quota_exceeded")]:
            fake = Fake()
            fake.add(status, {"error": {"code": code, "message": "m"}})
            with self.assertRaises(PriceApiError) as e:
                fake.client().price(URL)
            self.assertEqual((e.exception.status, e.exception.code), (status, code))
            self.assertEqual(len(fake.requests), 1)
            self.assertEqual(fake.pauses, [])

    def test_rate_limit_server_error_and_network_failure_are_retried(self):
        """Лимит в минуту, ошибка сервера и сетевой сбой повторяются."""
        self.fake.add(429, {"error": {"code": "rate_limited", "message": "m"}}, 4)
        self.fake.add(503, {"error": {"code": "unavailable", "message": "m"}}, 6)
        self.fake.add(0, None)
        self.fake.add(200, PRICE)

        price = self.fake.client().price(URL)

        self.assertEqual(price.price, 12990)
        self.assertEqual(len(self.fake.requests), 4)
        self.assertEqual(self.fake.pauses[:2], [4, 6])

    def test_prices_repeat_only_the_pending_urls_and_keep_the_order(self):
        """Пакет: повторяются только ссылки в pending, порядок сохраняется."""
        self.fake.add(200, {"results": [
            {"url": "https://a.ru/1", "status": "ok", "price": 100, "currency": "RUB", "cost": 1,
             "warnings": [{"code": "city_not_available", "message": "m"}]},
            {"url": "https://b.ru/2", "status": "pending"},
            {"url": "https://c.ru/3", "status": "error", "error": {"code": "not_loaded", "message": "m"}},
        ], "pending": 1, "retry_after": 10})
        self.fake.add(200, {"results": [{"url": "https://b.ru/2", "status": "ok", "price": 200}], "pending": 0, "retry_after": None})

        items = self.fake.client().prices(["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"])

        self.assertEqual([x.url for x in items], ["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"])
        self.assertEqual([x.status for x in items], ["ok", "ok", "error"])
        self.assertEqual(items[1].price, 200)
        self.assertEqual(items[0].cost, 1)
        self.assertEqual([w.code for w in items[0].warnings], [WarningCode.CITY_NOT_AVAILABLE])
        self.assertEqual(items[2].cost, 0)
        self.assertEqual(items[2].error.code, "not_loaded")
        self.assertEqual(self.fake.pauses, [10])
        self.assertEqual(self.fake.requests[1][3]["urls"], ["https://b.ru/2"])

    def test_prices_still_pending_at_the_timeout_give_the_finished_ones(self):
        """Пакет: при таймауте отдаются готовые ссылки."""
        for _ in range(5):
            self.fake.add(200, {"results": [{"url": "https://a.ru/1", "status": "ok", "price": 1},
                                            {"url": "https://b.ru/2", "status": "pending"}], "pending": 1, "retry_after": 10})
        with self.assertRaises(PendingTimeout) as e:
            self.fake.client().prices(["https://a.ru/1", "https://b.ru/2"], timeout=15)
        self.assertEqual([x.url for x in e.exception.partial_results], ["https://a.ru/1"])

    def test_prices_are_sent_by_100(self):
        """Пакет отправляется частями по 100."""
        urls = [f"https://a.ru/{i}" for i in range(150)]
        for part in (urls[:100], urls[100:]):
            self.fake.add(200, {"results": [{"url": u, "status": "ok", "price": 1} for u in part], "pending": 0})
        items = self.fake.client().prices(urls)
        self.assertEqual([x.url for x in items], urls)
        self.assertEqual(len(self.fake.requests), 2)

    def test_search_waits_for_pending(self):
        """Поиск ждёт pending."""
        self.fake.add(202, {"site": "wildberries.ru", "query": "ноутбук", "page": 1, "status": "pending", "retry_after": 5}, 5)
        self.fake.add(200, {"site": "wildberries.ru", "query": "ноутбук", "page": 1, "total": 1000, "cost": 2,
                            "warnings": [{"code": "city_not_available", "message": "m"}],
                            "items": [{"url": "https://www.wildberries.ru/catalog/1/detail.aspx", "title": "Laptop", "price": 50000, "rating": 4.8}]})
        result = self.fake.client().search("wildberries.ru", "ноутбук")
        self.assertEqual(result.total, 1000)
        self.assertEqual(result.items[0].price, 50000)
        self.assertEqual(result.cost, 2)
        self.assertEqual([w.code for w in result.warnings], [WarningCode.CITY_NOT_AVAILABLE])
        self.assertEqual(len(self.fake.requests), 2)

    def test_search_reads_brand_page_warning_links(self):
        """Поиск по названию бренда (dns-shop.ru): предупреждение brand_page со ссылками на категории бренда."""
        self.fake.add(200, {"site": "dns-shop.ru", "query": "casio", "page": 1, "total": 3, "cost": 1,
                            "warnings": [{"code": "brand_page", "message": "m", "links": ["https://www.dns-shop.ru/catalog/x/y/?brand=casio"]}],
                            "items": [{"url": "https://www.dns-shop.ru/product/1/", "title": "Watch", "price": 5000}]})
        result = self.fake.client().search("dns-shop.ru", "casio")
        self.assertEqual([w.code for w in result.warnings], [WarningCode.BRAND_PAGE])
        self.assertEqual(result.warnings[0].links, ["https://www.dns-shop.ru/catalog/x/y/?brand=casio"])

    def test_category_failure_is_a_plain_error(self):
        """Ошибка категории — обычная PriceApiError."""
        self.fake.add(422, {"site": "dns-shop.ru", "url": "https://www.dns-shop.ru/catalog/x/", "error": {"code": "no_products", "message": "m"}})
        with self.assertRaises(PriceApiError) as e:
            self.fake.client().category("https://www.dns-shop.ru/catalog/x/")
        self.assertNotIsInstance(e.exception, PageError)
        self.assertEqual(e.exception.code, "no_products")

    def test_account(self):
        """Аккаунт."""
        self.fake.add(200, {"plan": "trial", "active": True, "requests_limit": 1000, "requests_used": 10, "requests_left": 990, "per_minute": 60})
        account = self.fake.client().account()
        self.assertEqual(account.plan, "trial")
        self.assertEqual(account.requests_left, 990)
        self.assertEqual(self.fake.requests[0][0], "GET")


if __name__ == "__main__":
    unittest.main()
