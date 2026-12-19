"""Тесты на подменённом HTTP: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.

Запуск из папки python: python -m unittest discover -s tests
"""

import json
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from priceapiru import PageError, PendingTimeout, PriceApiClient, PriceApiError  # noqa: E402

URL = "https://shop.example.ru/product/1"
PRICE = {
    "url": URL, "price": 12990.0, "old_price": 15990, "currency": "RUB", "in_stock": True, "stock": "in_stock",
    "title": "Phone", "details": {"brand": "Acme", "specs": [{"name": "Storage", "value": "256 GB"}]},
    "source": "jsonld", "city": None, "checked_at": "2026-10-31T20:15:04Z", "cached": False,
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
        self.assertTrue(price.in_stock)
        self.assertEqual(price.stock, "in_stock")
        self.assertEqual(price.details.brand, "Acme")
        self.assertEqual(price.details.specs[0].value, "256 GB")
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

    def test_no_price_is_a_page_error_with_what_was_found(self):
        """Нет цены — исключение с тем, что нашлось на странице."""
        self.fake.add(422, {"url": URL, "price": None, "in_stock": True, "stock": "in_stock", "title": "Price on request",
                            "details": {"brand": "Acme"},
                            "error": {"code": "no_price", "message": "No price", "page_title": "Price on request"}})
        with self.assertRaises(PageError) as e:
            self.fake.client().price(URL)
        self.assertEqual(e.exception.code, "no_price")
        self.assertEqual(e.exception.partial.title, "Price on request")
        self.assertEqual(e.exception.partial.details.brand, "Acme")
        self.assertIsNone(e.exception.partial.price)
        self.assertEqual(len(self.fake.requests), 1)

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
            {"url": "https://a.ru/1", "status": "ok", "price": 100, "currency": "RUB"},
            {"url": "https://b.ru/2", "status": "pending"},
            {"url": "https://c.ru/3", "status": "error", "error": {"code": "not_loaded", "message": "m"}},
        ], "pending": 1, "retry_after": 10})
        self.fake.add(200, {"results": [{"url": "https://b.ru/2", "status": "ok", "price": 200}], "pending": 0, "retry_after": None})

        items = self.fake.client().prices(["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"])

        self.assertEqual([x.url for x in items], ["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"])
        self.assertEqual([x.status for x in items], ["ok", "ok", "error"])
        self.assertEqual(items[1].price, 200)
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
        self.fake.add(200, {"site": "wildberries.ru", "query": "ноутбук", "page": 1, "total": 1000, "cost": 1, "cached": False,
                            "items": [{"url": "https://www.wildberries.ru/catalog/1/detail.aspx", "title": "Laptop", "price": 50000, "rating": 4.8}]})
        result = self.fake.client().search("wildberries.ru", "ноутбук")
        self.assertEqual(result.total, 1000)
        self.assertEqual(result.items[0].price, 50000)
        self.assertEqual(len(self.fake.requests), 2)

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
