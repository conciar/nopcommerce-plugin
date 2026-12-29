"""Selling, in a real shop with a pretended Conciar. Started by smoke.sh."""
import re
import time

from shop import Admin, Customer, day, text, wait
from start import SHOP, admin, check, conciar, seen


def left(key):
    return seen()["stock"][key][0]


def last(order):
    return seen()["sales"][str(order)][-1]


def lines(order):
    return {line["external_id"].rstrip("0123456789") or line["kind"]: (line["kind"], line["total"]) for line in last(order)["lines"]}


def total(order):
    return round(sum(line["total"] for line in last(order)["lines"]), 2)


# ---- products from Conciar
status, page = admin.settings(Owner="conciar", SalesChannelId=4, ShippingMethodId=6)
check("the settings are saved", "3 product(s) linked" not in page and seen()["settings"] == {"sales_channel_id": 4, "shipping_method_id": 6}, page[:900])
status, page = admin.conciar("Sync")
check("products come", "3 product(s) linked" in page, page[:1500])
c = Customer(SHOP)
mug, page = c.product("mug")
check("with text, price, old price and picture", all(x in page for x in ("Holds &lt;300&gt; ml", "$12.50", "$15.00", "Potters")) and re.search(r"/images/thumbs/[^\"]*mug", page), text(page)[:900])
check("in their categories", 'href="/mug"' in c.get("/mugs") and "/mugs" in c.get("/kitchen"))
shirt, page = c.product("shirt")
name, sizes = c.options(page)
check("sizes are options", set(sizes) == {"S", "L"}, sizes)
check("each with its price", c.priced(shirt, {name: sizes["L"]}) == "$22.50", c.priced(shirt, {name: sizes["L"]}))
manual, _ = c.product("manual")
admin.conciar("Sync")
check("syncing again makes no second one", admin.request("/mug-2")[0] == 404)
check("and corrects nothing", not seen()["corrections"], seen()["corrections"])

# ---- stock
check("not more than there are", c.put(mug, 6) is not None)
check("a sold out size can't be ordered", c.put(shirt, 2, {name: sizes["L"]}) is not None)
stock = seen()["stock"]
conciar(at=100, stock={**stock, "product:1": [4, 100]})
admin.conciar("Sync")
check("sold at the till, gone here", admin.stock(mug) == 4, admin.stock(mug))
admin.set_stock(mug, 7)
admin.conciar("Sync")
check("counted here, known there", left("product:1") == 7 and [a["delta"] for a in seen()["corrections"].values()] == [3], seen()["corrections"])

# ---- an order
check("in the cart", c.put(mug, 2) is None and c.put(shirt, 1, {name: sizes["L"]}) is None and c.put(manual, 1) is None)
order = c.checkout()
check("the order is placed", isinstance(order, int), order)
check("Conciar waits for the payment", str(order) not in seen()["sales"])
admin.conciar("Sync")
check("its stock is not sold twice", admin.stock(mug) == 5 and left("product:1") == 7 and not len(seen()["corrections"]) > 1, (admin.stock(mug), seen()["corrections"]))
admin.order(order, "markorderaspaid")
o = last(order)
check("paid, it goes to Conciar", o["state"] == "paid" and total(order) == 52.5, o)
check("with its products", [(x["conciar_id"], x["conciar_variant_id"], x["qty"], x["total"]) for x in o["lines"] if x["kind"] == "product"] == [(1, None, 2, 25.0), (2, 22, 1, 22.5), (3, None, 1, 5.0)], o["lines"])
check("and its customer", o["customer"]["email"] == "renter@example.com" and o["billing_address"]["city"] == "Utrecht" and len(o["billing_address"]["country"]) == 2, o)
check("and its number is on the order", any(f"order C-{order}" in n for n in admin.notes(order)), admin.notes(order))
admin.conciar("Sync")
check("now both count the same", (admin.stock(mug), left("product:1"), left("variant:22")) == (5, 5, 0), (admin.stock(mug), seen()["stock"]))
check("and the size is sold out", c.put(shirt, 1, {name: sizes["L"]}) is not None)

# ---- shipped in Conciar
item = next(x["external_id"] for x in o["lines"] if x["conciar_id"] == 1)
shipment = {"id": 1, "order_external_id": str(order), "tracking_number": "3SABC", "tracking_url": "https://track.example/3SABC", "carrier": "PostNL", "lines": [{"external_id": item, "qty": 2}], "complete": False}
conciar(shipments=[shipment])
admin.conciar("Sync")
admin.conciar("Sync")
notes = [n for n in admin.notes(order) if "has been sent" in n]
check("shipped there is shipped here, once", len(notes) == 1 and "3SABC" in admin.shipments(order), (admin.notes(order), admin.shipments(order)))

# ---- cancelled
second = Customer(SHOP)
second.put(mug, 1)
order = second.checkout()
admin.order(order, "markorderaspaid")
admin.order(order, "cancelorder")
check("a cancelled order is cancelled there", last(order)["state"] == "cancelled", last(order))
admin.conciar("Sync")
check("and its stock is back on both sides", (admin.stock(mug), left("product:1")) == (5, 5), (admin.stock(mug), left("product:1")))
check("without corrections", len(seen()["corrections"]) == 1, seen()["corrections"])

# ---- coupons and gift cards
b = Customer(SHOP)
b.put(mug, 2)
check("an unknown code does nothing", "TENOFF" not in b.coupon("NOTHING") and "$25.00" in b.total(), b.total())
check("an expired one says why", "This coupon has expired." in b.coupon("OLD"))
b.coupon("tenoff")
check("a coupon counts", "$22.50" in b.total(), b.total())
page = b.gift_card("CARD-1234")
check("a gift card pays", "$7.50" in b.total(), b.total())
order = b.checkout()
check("an order with both", isinstance(order, int), order)
check("the money is off the card at once", seen()["card"] == 0 and len(seen()["reserved"]) == 1, seen()["card"])
again = Customer(SHOP)
again.put(mug, 1)
again.gift_card("CARD-1234")
check("and can't be spent again", "$12.50" in again.total(), again.total())
admin.conciar("Sync")
check("kept until it is paid", seen()["kept"], seen()["kept"])
admin.order(order, "markorderaspaid")
o, l = last(order), lines(order)
check("Conciar sees what paid for it", l["coupon"] == ("coupon", -2.5) and l["giftcard"] == ("gift_card", -15.0) and o["reservation"] in seen()["reserved"] and "CARD-1234" not in str(o), o)
check("and the sum is right", total(order) == 7.5, (total(order), l))
check("the code is not in this shop any more", "CARD-1234" not in admin.get(f"/Admin/Order/Edit/{order}"))

conciar(card=20.0)
b = Customer(SHOP)
b.put(mug, 1)
b.gift_card("CARD-1234")
b.total()
conciar(card=3.0)
changed = b.checkout()
check("a card that is worth less now is told first", "has changed" in str(changed), changed)
order = b.checkout()
check("then the order goes on", isinstance(order, int) and seen()["card"] == 0, order)
admin.order(order, "cancelorder")
check("a cancelled order gives the money back", seen()["card"] == 3.0 and str(order) not in seen()["sales"], seen()["card"])

b = Customer(SHOP)
b.put(mug, 1)
b.coupon("TENOFF")
b.total()
conciar(down=True)
stopped = b.checkout()
check("no order with a coupon nobody can check", "can't be checked right now" in str(stopped), stopped)
plain = Customer(SHOP)
plain.put(mug, 1)
order = plain.checkout()
check("without one, selling goes on", isinstance(order, int), order)
admin.order(order, "markorderaspaid")
check("Conciar hears of it later", str(order) not in seen()["sales"] and "Orders Conciar doesn't know yet" in text(admin.get(Admin.CONCIAR)))
conciar(down=False)
admin.conciar("Sync")
check("as soon as it can", last(order)["state"] == "paid")

# ---- a rental and a product in one order
tent, _ = c.product("party-tent")
mixed = Customer(SHOP)
check("both in one cart", mixed.add(tent, day(10), day(12)) is None and mixed.put(mug, 1) is None)
mixed.coupon("TENOFF")
check("a coupon is not for the rental", "$310.25" in mixed.total(), mixed.total())
order = mixed.checkout()
admin.order(order, "markorderaspaid")
sent_before = order
check("the product is an order", total(order) == 11.25, last(order))
booked = seen()["log"][-1]
check("and the tent a booking at its full price", booked["state"] == "paid" and booked["bookings"][0]["lines"] == [{"item": 7, "quantity": 1, "total": "299.00"}], booked)
only = Customer(SHOP)
only.add(tent, day(20), day(21))
check("a coupon for a rental alone says so", "not for rentals" in only.coupon("TENOFF"))

# ---- not sold any more
products = seen()["products"]
conciar(products=products[1:])
admin.conciar("Sync")
check("gone when Conciar stops selling it", 'href="/mug"' not in Customer(SHOP).get("/mugs"))
conciar(products=products)
admin.conciar("Sync")
check("and back again", 'href="/mug"' in Customer(SHOP).get("/mugs"))

# ---- the other way round
admin.settings(Owner="shop")
conciar(sent=[])
admin.conciar("Sync")
sent = {p["name"]: p for p in seen()["sent"]}
check("this shop's products go to Conciar", set(sent) == {"Mug", "Shirt", "Manual"} and sent["Mug"]["conciar_id"] == 1 and sent["Mug"]["price"] == 12.5 and sent["Mug"]["categories"] == [["Kitchen", "Mugs"]], sent)
check("with their sizes", [(v["options"], v["price"]) for v in sent["Shirt"]["variants"]] == [([{"name": "Size", "value": "S"}], 20), ([{"name": "Size", "value": "L"}], 22.5)], sent["Shirt"])
made = admin.make_product("Bowl", 9, 6)
conciar(sent=[])
admin.conciar("Sync")
sent = {p["name"]: p for p in seen()["sent"]}
check("a new one alone, with its stock", set(sent) == {"Bowl"} and sent["Bowl"]["stock"] == 6 and sent["Bowl"]["price"] == 9, sent)
admin.set_stock(made, 8)
admin.conciar("Sync")
check("its stock is shared", seen()["stock"][f"product:{1000 + made}"][0] == 8, seen()["stock"])
admin.remove_product(made)
conciar(sent=[])
admin.conciar("Sync")
check("deleted here, not sold there", [(p["name"], p["active"]) for p in seen()["sent"]] == [("Bowl", False)], seen()["sent"])

# ---- without orders
admin.set_stock(mug, 10)
admin.conciar("Sync")
p = Customer(SHOP)
p.put(mug, 1)
waiting = p.checkout()  # not paid, and only just placed when the setting changes
p = Customer(SHOP)
p.put(manual, 1)
p.coupon("TENOFF")
with_coupon = p.checkout()
before = len(seen()["corrections"])
admin.settings(Owner="shop", SendOrders=False)
admin.conciar("Sync")
here = admin.stock(mug)
p = Customer(SHOP)
check("in the cart again", p.put(mug, 1) is None)
order = p.checkout()
admin.order(order, "markorderaspaid")
time.sleep(21)  # stock of an order placed just now isn't judged yet
admin.conciar("Sync")
check("orders stay here, their stock is told", not {str(order), str(waiting)} & set(seen()["sales"]) and len(seen()["corrections"]) > before and (here, admin.stock(mug), left("product:1")) == (9, 8, 8), (here, admin.stock(mug), left("product:1"), list(seen()["corrections"].values())[before:]))

admin.order(with_coupon, "markorderaspaid")
check("one with a coupon still goes, so the coupon counts", last(with_coupon)["reservation"] in seen()["reserved"], with_coupon)
admin.order(sent_before, "cancelorder")
admin.conciar("Sync")
check("one Conciar has already is still cancelled there, and counted once", last(sent_before)["state"] == "cancelled" and admin.stock(mug) == left("product:1") == 9, (admin.stock(mug), left("product:1"), here))

admin.settings(Owner="shop", SendOrders=True)
p = Customer(SHOP)
p.put(mug, 1)
order = p.checkout()
admin.order(order, "markorderaspaid")
admin.conciar("Sync")
check("switched on again, new orders go, and old ones don't", last(order)["state"] == "paid" and str(waiting) not in seen()["sales"] and admin.stock(mug) == left("product:1") == 8, (admin.stock(mug), left("product:1")))

# ---- the end
problems = [line for line in admin.log() if "onciar" in line and "Warning" not in line and "Error 404" not in line]
check("nothing wrong in the log", not problems, problems)
admin.plugin("Uninstall", "uninstall-plugin-link-Misc.Conciar")
check("uninstalls, and the shop goes on", Customer(SHOP).request("/mug")[0] == 200)
print("OK")
