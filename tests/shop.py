"""Drives a real nopCommerce over HTTP, the way a merchant and a customer do. Standard library only."""
import datetime
import gzip
import html
import http.cookiejar
import json
import re
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid


def body(response):
    raw = response.read()
    return (gzip.decompress(raw) if response.headers.get("Content-Encoding") == "gzip" else raw).decode("utf-8", "replace")


class Browser:
    """One person with their own cookies."""

    def __init__(self, base):
        self.base = base.rstrip("/")
        self.jar = http.cookiejar.CookieJar()
        self.open_ = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar))
        self.url = ""

    def request(self, path, data=None, headers=None, timeout=90):
        url = path if path.startswith("http") else self.base + path
        # gzip as browsers send it: with Python's own "identity", ASP.NET Core drops all but the first of
        # several actions on one address, and nopCommerce tells its admin buttons apart that way
        request = urllib.request.Request(url, data=data, headers={
            "User-Agent": "Mozilla/5.0 (Macintosh) smoke", "Accept-Encoding": "gzip", **(headers or {})})
        try:
            with self.open_.open(request, timeout=timeout) as response:
                self.url = response.url
                return response.status, body(response)
        except urllib.error.HTTPError as e:
            self.url = e.url
            return e.code, body(e)

    def get(self, path):
        status, body = self.request(path)
        assert status == 200, f"GET {path}: {status}\n{body[:1500]}"
        return body

    def post(self, path, fields, page=None, ajax=False):
        """page: where the form is; its antiforgery token goes along."""
        if page is not None:
            fields = {**fields, "__RequestVerificationToken": token(page if "<" in page else self.get(page))}
        headers = {"Content-Type": "application/x-www-form-urlencoded; charset=UTF-8"}
        if ajax:
            headers["X-Requested-With"] = "XMLHttpRequest"
        return self.request(path, urllib.parse.urlencode(fields).encode(), headers)

    def upload(self, path, name, file, page):
        mark = uuid.uuid4().hex
        parts = f'--{mark}\r\nContent-Disposition: form-data; name="__RequestVerificationToken"\r\n\r\n{token(self.get(page))}\r\n'
        parts += f'--{mark}\r\nContent-Disposition: form-data; name="{name}"; filename="plugin.zip"\r\nContent-Type: application/zip\r\n\r\n'
        with open(file, "rb") as f:
            body = parts.encode() + f.read() + f"\r\n--{mark}--\r\n".encode()
        return self.request(path, body, {"Content-Type": f"multipart/form-data; boundary={mark}"})


def token(page):
    found = re.search(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"', page)
    assert found, "no antiforgery token on the page:\n" + page[:800]
    return found[1]


def form(page):
    """The fields of a form as a browser would send them."""
    fields = {}
    for tag in re.findall(r"<input\b[^>]*>", page):
        attribute = lambda name: (re.search(rf'\b{name}="([^"]*)"', tag) or [None, None])[1]
        name, kind = attribute("name"), attribute("type") or "text"
        if not name or name == "__RequestVerificationToken" or kind in ("submit", "button", "file"):
            continue
        if kind in ("checkbox", "radio"):
            if re.search(r"\bchecked\b", tag):
                fields[name] = html.unescape(attribute("value") or "on")
        elif name not in fields:
            fields[name] = html.unescape(attribute("value") or "")
    for name, body_ in re.findall(r'(?s)<textarea\b[^>]*\bname="([^"]*)"[^>]*>(.*?)</textarea>', page):
        fields[name] = html.unescape(body_).strip()
    for tag, options in re.findall(r"(?s)(<select\b[^>]*>)(.*?)</select>", page):
        name = re.search(r'\bname="([^"]*)"', tag)
        chosen = [re.search(r'value="([^"]*)"', o)[1] for o in re.findall(r"<option\b[^>]*>", options) if re.search(r"\bselected\b", o)]
        first = re.search(r'<option\b[^>]*value="([^"]*)"', options)
        if name and (chosen or (first and "multiple" not in tag)):
            fields[name[1]] = html.unescape(chosen[0] if chosen else first[1])
    return fields


def text(page):
    """What someone reads there: the shop's notifications (which a script shows) and the page without the admin's menu."""
    notes = [a if yes == "True" else b for yes, a, b in re.findall(r"var message = '(\w+)' == 'True' \? '(.*?)' : \"(.*?)\";", page)]
    page = " ".join(notes) + " " + page[max(0, page.find('<div class="content-wrapper"')):]
    page = re.sub(r"(?s)<(script|style).*?</\1>", " ", page)
    return " ".join(html.unescape(re.sub(r"<[^>]+>", " ", page)).split())


def wait(what, check, seconds=120):
    end = time.time() + seconds
    while time.time() < end:
        try:
            if (answer := check()):
                return answer
        except (OSError, AssertionError):
            pass
        time.sleep(1)
    raise SystemExit(f"Waited {seconds} seconds for: {what}")


class Admin(Browser):
    EMAIL = "admin@shop.test"
    PASSWORD = "Local-test-1"  # of a shop that exists for a few minutes

    def install(self, database):
        wait("nopCommerce", lambda: self.request("/install")[0] == 200)
        status, body = self.post("/install", {
            "AdminEmail": self.EMAIL, "AdminPassword": self.PASSWORD, "ConfirmPassword": self.PASSWORD, "Country": "US-en-US",
            "InstallSampleData": "false", "InstallRegionalResources": "false", "SubscribeNewsletters": "false",
            "CreateDatabaseIfNotExists": "true", "ConnectionStringRaw": "false", "IntegratedSecurity": "false", **database,
        }, "/install")
        assert status == 200 and "validation-summary-errors" not in body, text(body[body.find("validation-summary-errors"):])[:1500]
        try:
            self.request("/install/restartapplication", timeout=10)  # what the page does by itself
        except OSError:
            pass
        wait("the shop after installing", lambda: "/install" not in self.url if self.request("/login")[0] == 200 else False)

    def login(self):
        page = self.get("/login")
        self.post("/login?returnUrl=%2FAdmin", {"Email": self.EMAIL, "Password": self.PASSWORD, "RememberMe": "true"}, page)
        assert "/Admin" in self.url, f"not signed in: {self.url}"

    def add_plugin(self, file):
        self.upload("/Admin/Plugin/UploadPluginsAndThemes", "archivefile", file, "/Admin/Plugin/List")
        self.restart()  # an uploaded plugin can be installed after this
        self.plugin("Install", "install-plugin-link-Misc.Conciar")

    def plugin(self, action, button):
        status, body = self.post("/Admin/Plugin/List", {button: action}, "/Admin/Plugin/List")
        assert status == 200, f"{action}: {status} {text(body)[:800]}"
        self.restart()

    def restart(self):
        self.post("/Admin/Plugin/List", {"plugin-apply-changes": "x"}, "/Admin/Plugin/List")
        try:
            self.request("/Admin/Common/RestartApplication", timeout=10)  # what the page does by itself
        except OSError:
            pass
        time.sleep(2)
        wait("the shop after a restart", lambda: self.request("/login")[0] == 200)

    CONCIAR = "/Admin/Conciar/Configure"

    def conciar(self, action, fields=None):
        status, body = self.post(f"/Admin/Conciar/{action}", fields or {}, self.CONCIAR)
        return status, text(body)

    def settings(self, **changes):
        """Saves the plugin's page with these values changed."""
        page = self.get(self.CONCIAR)
        return self.conciar("Configure", {**form(next(f for f in page.split("<form") if 'id="conciar-save"' in f)), **changes})

    def product_form(self, product):
        page = self.get(f"/Admin/Product/Edit/{product}")
        return page, form(page[page.index('id="product-form"'):])

    def stock(self, product):
        return int(self.product_form(product)[1]["StockQuantity"])

    def set_stock(self, product, quantity):
        page, fields = self.product_form(product)
        status, body = self.post(f"/Admin/Product/Edit/{product}", {**fields, "StockQuantity": quantity, "save-continue": "x"}, page)
        assert status == 200 and self.stock(product) == quantity, text(body)[:800]

    def make_product(self, name, price, stock):
        page = self.get("/Admin/Product/Create")
        fields = form(page[page.index('id="product-form"'):])
        self.post("/Admin/Product/Create", {**fields, "Name": name, "Price": price, "Published": "true", "ManageInventoryMethodId": 1, "StockQuantity": stock, "save-continue": "x"}, page)
        return int(self.url.rsplit("/", 1)[1])

    def remove_product(self, product):
        self.post(f"/Admin/Product/Delete/{product}", {"Id": product}, f"/Admin/Product/Edit/{product}")

    def form(self, page, field):
        """The form on a page that has this field."""
        return form(next(f for f in page.split("<form") if f'name="{field}"' in f))

    def make_discount(self, name, kind, percentage):
        page = self.get("/Admin/Discount/Create")
        self.post("/Admin/Discount/Create", {**self.form(page, "DiscountPercentage"), "Name": name, "DiscountTypeId": kind, "UsePercentage": "true", "DiscountPercentage": percentage, "IsActive": "true", "save-continue": "x"}, page)
        assert "/Discount/Edit/" in self.url, self.url

    def refund(self, order_id, amount):
        page = f"/Admin/Order/PartiallyRefundOrderPopup/{order_id}?online=False&btnId=x"
        status, body = self.post(page, {"partialrefundorder": "x", "Id": order_id, "AmountToRefund": amount}, page)
        assert status == 200 and "validation-summary-errors" not in body, text(body)[:500]

    def shipments(self, order_id):
        page = self.get(f"/Admin/Order/Edit/{order_id}")
        return self.post("/Admin/Order/ShipmentsByOrder", {"OrderId": order_id, "draw": 1, "start": 0, "length": 50}, page, ajax=True)[1]

    def order(self, order_id, button, fields=None):
        page = f"/Admin/Order/Edit/{order_id}"
        status, body = self.post(page, {button: "x", "Id": order_id, **(fields or {})}, page)
        assert status == 200, f"{button}: {status} {text(body)[:800]}"
        return text(body)

    def notes(self, order_id):
        page = self.get(f"/Admin/Order/Edit/{order_id}")
        status, body = self.post("/Admin/Order/OrderNotesSelect", {"OrderId": order_id, "draw": 1, "start": 0, "length": 50}, page, ajax=True)
        assert status == 200, body[:500]
        return [html.unescape(n["Note"]) for n in json.loads(body)["Data"] or []]

    def log(self):
        page = self.get("/Admin/Log/List")
        status, body = self.post("/Admin/Log/LogList", {"draw": 1, "start": 0, "length": 100}, page, ajax=True)
        assert status == 200, body[:500]
        return [f'{entry["LogLevel"]}: {entry["ShortMessage"]}' for entry in json.loads(body)["Data"] or []]


class Customer(Browser):
    def product(self, slug):
        page = self.get("/" + slug)
        return int(re.search(r'data-productid="(\d+)"', page)[1]), page

    @staticmethod
    def dates(product, start, end, quantity=1):
        us = lambda d: f"{d.month}/{d.day}/{d.year}"
        return {f"rental_start_date_{product}": us(start), f"rental_end_date_{product}": us(end), f"addtocart_{product}.EnteredQuantity": quantity}

    def price(self, product, start, end):
        status, body = self.post(f"/shoppingcart/productdetails_attributechange/{product}/False/False", self.dates(product, start, end), "/", ajax=True)
        assert status == 200, body[:500]
        return json.loads(body)["price"]

    def add(self, product, start, end, quantity=1):
        """The message, when it can't go in the cart."""
        status, body = self.post(f"/addproducttocart/details/{product}/1", self.dates(product, start, end, quantity), "/", ajax=True)
        assert status == 200, body[:500]
        answer = json.loads(body)
        return None if answer.get("success") else " ".join([answer["message"]] if isinstance(answer["message"], str) else answer["message"])

    @staticmethod
    def options(page):
        """The field and the choices of a product with one attribute."""
        found = re.search(r'(?s)<select[^>]*name="(product_attribute_\d+)".*?</select>', page)
        assert found, "no options on the page"
        return found[1], {label.split(" [")[0].strip(): value for value, label in re.findall(r'<option[^>]*value="(\d+)"[^>]*>([^<]*)', found[0]) if value != "0"}

    def priced(self, product, chosen):
        return json.loads(self.post(f"/shoppingcart/productdetails_attributechange/{product}/False/False", {**chosen, f"addtocart_{product}.EnteredQuantity": 1}, "/", ajax=True)[1])["price"]

    def put(self, product, quantity=1, chosen=None):
        """The message, when it can't go in the cart."""
        status, body = self.post(f"/addproducttocart/details/{product}/1", {**(chosen or {}), f"addtocart_{product}.EnteredQuantity": quantity}, "/", ajax=True)
        assert status == 200, body[:500]
        answer = json.loads(body)
        return None if answer.get("success") else str(answer["message"])

    def coupon(self, code):
        return text(self.post("/cart", {"discountcouponcode": code, "applydiscountcouponcode": "x"}, "/cart")[1])

    def gift_card(self, code):
        return text(self.post("/cart", {"giftcardcouponcode": code, "applygiftcardcouponcode": "x"}, "/cart")[1])

    def total(self):
        """What the cart says it costs."""
        page = self.get("/cart")
        return text(page[page.index('class="cart-total"'):].split("</table>")[0])

    def checkout(self, email="renter@example.com"):
        """The order number, or the message that stopped it."""
        self.get("/login/checkoutasguest")
        page = self.get("/onepagecheckout")
        options = re.search(r'(?s)<select[^>]*name="BillingNewAddress.CountryId".*?</select>', page)
        country = next((value for value in re.findall(r'value="(\d+)"', options[0]) if value != "0"), 0) if options else 0
        states = json.loads(self.get(f"/country/getstatesbycountryid?countryId={country}&addSelectStateItem=false")) if country else []
        state = next((s["id"] for s in states if s["id"]), 0)
        step = lambda path, fields: json.loads(self.post(path, fields, page, ajax=True)[1])
        address = {
            "BillingNewAddress.FirstName": "Rens", "BillingNewAddress.LastName": "Huurder", "BillingNewAddress.Email": email,
            "BillingNewAddress.CountryId": country, "BillingNewAddress.StateProvinceId": state, "BillingNewAddress.City": "Utrecht",
            "BillingNewAddress.Address1": "Straat 1", "BillingNewAddress.ZipPostalCode": "1234AB", "BillingNewAddress.PhoneNumber": "0612345678",
        }
        answer = step("/checkout/OpcSaveBilling", address)
        assert not answer.get("error"), f'{answer.get("message")} (country {country}, state {state})'
        if answer.get("goto_section") == "shipping":
            answer = step("/checkout/OpcSaveShipping", {"shipping_address_id": 0, **{k.replace("Billing", "Shipping"): v for k, v in address.items()}})
        if answer.get("goto_section") == "shipping_method":
            offered = re.search(r'name="shippingoption"[^>]*value="([^"]+)"', answer["update_section"]["html"])
            assert offered, text(answer["update_section"]["html"])[:800]
            answer = step("/checkout/OpcSaveShippingMethod", {"shippingoption": html.unescape(offered[1])})
        if answer.get("goto_section") == "payment_method":
            answer = step("/checkout/OpcSavePaymentMethod", {"paymentmethod": "Payments.CheckMoneyOrder"})
        if answer.get("goto_section") == "payment_info":
            answer = step("/checkout/OpcSavePaymentInfo", {})
        assert answer.get("goto_section") == "confirm_order", str(answer)[:800]
        answer = step("/checkout/OpcConfirmOrder", {})
        if answer.get("success"):
            return int(re.search(r"/orderdetails/(\d+)|orderid=(\d+)|completed/(\d+)", self.get("/checkout/completed/"))[1])
        return answer.get("message") or text(answer["update_section"]["html"])


def day(days):
    return datetime.date.today() + datetime.timedelta(days=days)
