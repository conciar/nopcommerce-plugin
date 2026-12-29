"""
A pretended Conciar. For rent: one tent (two of them), 100 a day, 75 deposit. For sale: a mug, a shirt in
two sizes and a download. Coupons TENOFF (10%), SHIPFREE and OLD, gift card CARD-1234. What it did is at /_seen.
"""
import base64
import datetime
import json
import sys
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

S = {"token": 0, "refresh": 0, "offered": True, "price": None, "down": False, "orders": {}, "log": [], "changes": [], "currency": sys.argv[1] if len(sys.argv) > 1 else "USD"}

PICTURE = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")


def item(id, name, sku, price, **more):
    return {"id": id, "sku": sku, "barcode": None, "name": name, "description": None, "translations": {}, "manufacturer": None, "digital": False, "weight_grams": 400, "length_mm": 100,
            "width_mm": None, "height_mm": None, "tax_rate": "0.00", "categories": [["Kitchen", "Mugs"]], "images": [], "price": price, "compare_price": None, "currency": S["currency"],
            "out_of_stock": False, "variants": [], **more}


def variant(id, size, price):
    return {"id": id, "sku": f"SHIRT-{size}", "barcode": None, "options": [{"name": "Size", "value": size}], "price": price, "compare_price": None, "currency": S["currency"], "out_of_stock": False}


S.update({
    "products": [
        item(1, "Mug", "MUG", "12.50", description="Holds <300> ml", manufacturer="Potters", compare_price="15.00", images=[{"id": "91", "url": "http://conciar.test:8095/picture.png?signed=1"}]),
        item(2, "Shirt", None, None, categories=[["Clothes"]], variants=[variant(21, "S", "20.00"), variant(22, "L", "22.50")]),
        item(3, "Manual", "PDF", "5.00", digital=True, categories=[]),
    ],
    # [how many, when it changed]
    "stock": {"product:1": [5, 1], "variant:21": [3, 1], "variant:22": [1, 1]}, "at": 1,
    "corrections": {}, "sales": {}, "sold": {}, "shipments": [], "sent": [], "uploads": [], "reserved": {}, "kept": [], "released": [], "card": 15.0, "settings": {},
})


def move(key, units):
    if units and key in S["stock"]:
        S["at"] += 1
        S["stock"][key] = [S["stock"][key][0] + units, S["at"]]


def levels(keys):
    return [{"type": k.split(":")[0], "id": int(k.split(":")[1]), "available": S["stock"][k][0] if k in S["stock"] else None} for k in keys]


def where(line):
    return f"variant:{line['conciar_variant_id']}" if line.get("conciar_variant_id") else f"product:{line.get('conciar_id')}"


def worth(cart):
    """What codes are worth for a cart."""
    lines = round(sum(float(line["total"]) for line in cart["lines"]), 2)
    goods, shipping, rows = max(0, round(lines + float(cart["discount"]), 2)), float(cart["shipping"]), []
    for code in cart["codes"]:
        row = {"code": code, "kind": "coupon", "valid": True, "reason": None, "message": None, "label": code.upper(), "amount": 0, "lines": None, "shipping": False, "tax": "share"}
        if code.upper() == "TENOFF":
            row["amount"] = round(lines * 0.1, 2)
            goods = round(goods - row["amount"], 2)
        elif code.upper() == "SHIPFREE":
            row.update(amount=shipping, shipping=True)
            shipping = 0
        elif code.upper() == "OLD":
            row.update(valid=False, reason="not_redeemable", message="This coupon has expired.")
        elif code.upper() == "CARD-1234":
            row.update(kind="gift_card", label="•••• 1234", tax="none", balance=S["card"], amount=min(S["card"], round(goods + shipping + float(cart["fees"]), 2)), valid=S["card"] > 0)
        else:
            row.update(kind=None, valid=False, reason="unknown", label=None)
        rows.append(row)
    return rows


def minutes(text):
    return datetime.datetime.strptime(text, "%Y-%m-%d %H:%M")


def free(start, end, but=None):
    return 2 - sum(line["quantity"] for key, order in S["orders"].items() if key != but and order["state"] != "cancelled"
                   for b in order["bookings"] if minutes(b["pickup_at"]) < end and minutes(b["return_at"]) > start for line in b["lines"])


def view(key):
    order = S["orders"].get(key)
    return [{"id": hash((key, n)) % 10000, "key": key, "reference": f"R-{n + 1}", "status": order.get("status") or ("cancelled" if order["state"] == "cancelled" else "reserved"),
             "pickup_at": b["pickup_at"], "return_at": b["return_at"], "items": "1× Party tent"} for n, b in enumerate(order["bookings"])] if order else []


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def answer(self, status, data):
        body = json.dumps(data).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def handle_(self):
        url = urllib.parse.urlparse(self.path)
        q = dict(urllib.parse.parse_qsl(url.query))
        raw = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        body = json.loads(raw or "{}") if not raw.startswith(b"--") else {}
        if url.path == "/picture.png":
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(PICTURE)))
            self.end_headers()
            return self.wfile.write(PICTURE)
        path = url.path
        if path == "/_seen":
            return self.answer(200, S)
        if path == "/_set":
            S.update(body)
            return self.answer(200, {})
        if S["down"]:
            return self.answer(503, {"message": "Down"})
        if path == "/nopcommerce/v1/register":
            assert body["redirect_uri"] == body["site_url"] + "/Admin/Conciar/Callback", body
            return self.answer(201, {"client_id": "client-1"})
        if path == "/oauth/token":
            if body["grant_type"] == "refresh_token" and body["refresh_token"] != f"refresh-{S['refresh']}":
                return self.answer(400, {"error": "invalid_grant"})
            S["token"] += 1
            S["refresh"] += 1
            return self.answer(200, {"access_token": f"access-{S['token']}", "refresh_token": f"refresh-{S['refresh']}", "expires_in": 1296000})
        if self.headers.get("Authorization") != f"Bearer access-{S['token']}":
            return self.answer(401, {"message": "Unauthenticated."})
        path = path.removeprefix("/nopcommerce/v1/")
        if path == "connection":
            S["settings"].update(body)
            return self.answer(200, {"sales_channel_id": S["settings"].get("sales_channel_id"), "sales_channels": [{"id": 4, "name": "Webshop"}],
                                     "shipping_method_id": S["settings"].get("shipping_method_id"), "shipping_methods": [{"id": 6, "name": "PostNL"}], "organization": {"guid": "org-1", "name": "Tents & Co", "currency": S["currency"], "timezone": "UTC"}, "connected_by": "owner@example.com", "features": {"rental": True, "catalogue": True, "orders": True, "shipments": True, "vouchers": True}, "offered": 1})
        if path == "rental/items":
            tent = {"id": 7, "sku": "TENT", "name": "Party tent", "description": "Fits <30> people", "category": {"id": 3, "name": "Tents"}, "image_url": None, "quantity": 2,
                    "rates": {"hour": None, "day": "100.00", "week": None}, "tax_rate": 21, "deposit": "75.00"}
            return self.answer(200, {"items": [tent] if S["offered"] else [], "next": None})
        if path == "rental/quote":
            start, end = minutes(q["pickup_at"]), minutes(q["return_at"])
            days = max(1, -(-int((end - start).total_seconds()) // 86400))
            return self.answer(200, {"item": 7, "available": free(start, end), "price": S["price"] or f"{days * 100 - (days > 2) * 1}.00", "net": "1.00", "label": f"{days} days", "deposit": "75.00"})
        if path == "rental/days":
            first = datetime.date.fromisoformat(q["from"])
            days = [first + datetime.timedelta(days=n) for n in range(int(q["days"]))]
            return self.answer(200, {"days": {str(d): free(minutes(f"{d} {q['pickup_time']}"), minutes(f"{d} {q['return_time']}")) for d in days}})
        if path == "rental/orders":
            S["log"].append(body)
            key = body["key"]
            if body["state"] == "cancelled":
                if key in S["orders"]:
                    S["orders"][key]["state"] = "cancelled"
                return self.answer(200, {"bookings": view(key)})
            assert body["customer"]["email"] and body["bookings"], body
            for b in body["bookings"]:
                left = free(minutes(b["pickup_at"]), minutes(b["return_at"]), key)
                if left < sum(line["quantity"] for line in b["lines"]):
                    return self.answer(409, {"message": "Not free", "code": "unavailable", "items": [{"item": 7, "name": "Party tent", "available": left}]})
            S["orders"][key] = body
            return self.answer(200, {"bookings": view(key)})
        if path == "rental/changes":
            changed, S["changes"] = S["changes"], []
            return self.answer(200, {"bookings": [b for key in changed for b in view(key)], "next": int(q["since"])})
        if path == "products" and self.command == "GET":
            left = [p for p in S["products"] if p["id"] > int(q["after"])]
            page = [{**p, "available": S["stock"].get(f"product:{p['id']}", [None])[0], "variants": [{**v, "available": S["stock"].get(f"variant:{v['id']}", [None])[0]} for v in p["variants"]]} for p in left[:2]]
            return self.answer(200, {"products": page, "next": page[-1]["id"] if len(left) > 2 else None})
        if path == "products":
            S["sent"] += body["products"]
            answers = []
            for p in body["products"]:
                assert p["name"] and isinstance(p["active"], bool), p
                id = p.get("conciar_id") or 1000 + int(p["external_id"])
                for key, x in [(f"product:{id}", p)] + [(f"variant:{2000 + int(v['external_id'])}", v) for v in p.get("variants") or []]:
                    if x.get("stock") is not None and key not in S["stock"]:
                        S["at"] += 1
                        S["stock"][key] = [x["stock"], S["at"]]
                answers.append({"external_id": p["external_id"], "conciar_id": id, "created": True, "variants": [{"external_id": v["external_id"], "conciar_id": 2000 + int(v["external_id"])} for v in p.get("variants") or []],
                                "missing_images": [i for i in p.get("images") or [] if i not in S["uploads"]], "warnings": []})
            return self.answer(200, {"products": answers})
        if path.endswith("/images"):
            fields = {part.split(b'name="')[1].split(b'"')[0] if b'name="' in part else part.split(b"name=")[1].split(b"\r\n")[0].split(b";")[0]: part.split(b"\r\n\r\n", 1)[1].rstrip(b"\r\n-") for part in raw.split(raw.split(b"\r\n")[0])[1:] if b"name=" in part}
            assert {b"external_id", b"position", b"file"} <= set(fields), fields.keys()
            S["uploads"].append(fields[b"external_id"].decode())
            return self.answer(200, {})
        if path == "stock" and self.command == "GET":
            asked = [v for k, v in urllib.parse.parse_qsl(url.query) if k == "items[]"]
            keys = asked or [k for k, (_, at) in S["stock"].items() if at > int(q.get("after") or 0)]
            return self.answer(200, {"stock": levels(keys), "next": str(S["at"]), "more": False})
        if path == "stock":
            for a in body["adjustments"]:
                if a["key"] not in S["corrections"]:
                    S["corrections"][a["key"]] = a
                    move(where(a), a["delta"])
            return self.answer(200, {})
        if path == "orders":
            assert body["lines"] and len({line["external_id"] for line in body["lines"]}) == len(body["lines"]), body
            id = body["external_id"]
            S["sales"].setdefault(id, []).append(body)
            taken = {}
            for line in body["lines"]:
                if line["kind"] == "product":
                    taken[where(line)] = taken.get(where(line), 0) + line["stock_taken"]
            for key in {*taken, *S["sold"].get(id, {})}:
                move(key, S["sold"].get(id, {}).get(key, 0) - taken.get(key, 0))
            S["sold"][id] = taken
            return self.answer(200, {"reference": f"C-{id}", "status": body["state"]})
        if path == "shipments":
            return self.answer(200, {"shipments": S["shipments"], "next": 1, "more": False})
        if path == "vouchers/check":
            return self.answer(200, {"codes": worth(body)})
        if path == "vouchers/reserve":
            rows = worth(body)
            if any(not r["valid"] or abs(r["amount"] - e) > 0.004 for r, e in zip(rows, body["expected"], strict=True)):
                return self.answer(409, {"status": "changed", "code": "changed", "message": "Changed", "codes": rows})
            S["reserved"][body["key"]] = rows
            S["card"] = round(S["card"] - sum(r["amount"] for r in rows if r["kind"] == "gift_card"), 2)
            return self.answer(200, {"status": "reserved"})
        if path == "vouchers/keep":
            S["kept"] += body["keys"]
            return self.answer(200, {})
        if path == "vouchers/release":
            S["released"].append(body["key"])
            S["card"] = round(S["card"] + sum(r["amount"] for r in S["reserved"].pop(body["key"], []) if r["kind"] == "gift_card"), 2)
            return self.answer(200, {"status": "released"})
        return self.answer(404, {"message": path})

    do_GET = do_POST = do_DELETE = handle_


ThreadingHTTPServer(("0.0.0.0", 8095), Handler).serve_forever()
