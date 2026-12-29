"""
Orders with VAT, paid shipping, discounts, coupons and gift cards, in a real shop with a pretended Conciar.
Whatever is in an order, what Conciar gets must add up to what the customer paid. Started by smoke.sh.
"""
import re

from shop import Admin, Customer, day, text
from start import SHOP, admin, check, conciar, seen


def last(order):
    return seen()["sales"][str(order)][-1]


def paid(customer, order):
    """What nopCommerce says the order costs."""
    page = text(customer.get(f"/orderdetails/{order}"))
    return float(re.search(r"Order Total: \$([\d.,]+)", page)[1].replace(",", ""))


def lines(order):
    return {line["external_id"].rstrip("0123456789") or line["kind"]: (line["total"], line["tax"]) for line in last(order)["lines"]}


def total(order):
    return round(sum(line["total"] for line in last(order)["lines"]), 2)


def place(customer):
    order = customer.checkout()
    check("the order is placed", isinstance(order, int), order)
    admin.order(order, "markorderaspaid")
    return order


# ---- a shop that keeps its prices without 21% VAT, and asks 10 for shipping
settings = admin.get(Admin.CONCIAR)
select = settings[settings.index('name="TaxCategoryId"'):].split("</select>")[0]
category = max(int(value) for value in re.findall(r'value="(\d+)"', select))
status, body = admin.post("/Admin/FixedOrByCountryStateZip/FixedRateUpdate", {"TaxCategoryId": category, "Rate": 21}, "/Admin/FixedOrByCountryStateZip/Configure", ajax=True)
check("21% VAT", status == 200, body[:300])
for method in (1, 2, 3):
    status, body = admin.post("/Admin/FixedByWeightByTotal/UpdateFixedShippingRate", {"ShippingMethodId": method, "Rate": 10}, "/Admin/FixedByWeightByTotal/Configure", ajax=True)
    check("paid shipping", status == 200, body[:300])
page = admin.get("/Admin/Setting/Tax")
fields = admin.form(page, "PricesIncludeTax")
status, body = admin.post("/Admin/Setting/Tax", {**fields, "ShippingIsTaxable": "true", "ShippingTaxClassId": category, "DefaultTaxAddress.ZipPostalCode": "1234AB"}, page)
saved = admin.form(admin.get("/Admin/Setting/Tax"), "PricesIncludeTax")
check("VAT on shipping", saved.get("ShippingIsTaxable") == "true" and saved["ShippingTaxClassId"] == str(category), ({k: v for k, v in saved.items() if "Shipping" in k}, re.findall(r'field-validation-error[^>]*>(.{0,200})', body)))

products = seen()["products"]
products[0] = {**products[0], "tax_rate": "21.00", "price": "12.10", "compare_price": None}
stock = seen()["stock"]
conciar(products=products, card=20.0, stock={**stock, "product:1": [100, 1]})
admin.settings(Owner="conciar", TaxCategoryId=category)
status, page = admin.conciar("Sync")
check("synced", "3 product(s) linked" in page, page[:900])
c = Customer(SHOP)
mug, page = c.product("mug")
check("the price without VAT", "$10.00" in page, text(page)[:600])

check("in the cart", c.put(mug, 2) is None)
order = place(c)
check("goods and shipping, VAT included", lines(order) == {"product": (24.2, 4.2), "shipping": (12.1, 2.1)} and total(order) == paid(c, order) == 36.3, (last(order), paid(c, order)))

c = Customer(SHOP)
c.put(mug, 2)
c.coupon("TENOFF")
order = place(c)
check("a coupon with its VAT", lines(order)["coupon"] == (-2.42, -0.42) and total(order) == paid(c, order) == 33.88, (last(order), paid(c, order)))

c = Customer(SHOP)
c.put(mug, 2)
c.coupon("SHIPFREE")
order = place(c)
check("a coupon for shipping", lines(order) == {"product": (24.2, 4.2), "shipping": (12.1, 2.1), "coupon": (-12.1, -2.1)} and total(order) == paid(c, order) == 24.2, (last(order), paid(c, order)))

# ---- the shop's own discounts next to Conciar's codes
admin.make_discount("Spring", 20, 10)  # 10% off the products
admin.make_discount("Everything", 1, 5)  # 5% off the total
c = Customer(SHOP)
c.put(mug, 2)
c.coupon("TENOFF")
c.gift_card("CARD-1234")
order = place(c)
l = lines(order)
check("all of it together", l["discount"] == (-2.42, -0.42) and l["coupon"] == (-2.42, -0.42) and l["total"][0] < 0 and l["giftcard"] == (-20.0, 0) and total(order) == paid(c, order), (last(order), paid(c, order)))

c = Customer(SHOP)
tent, _ = c.product("party-tent")
conciar(card=20.0)
c.put(mug, 2)
check("with a rental in the same cart", c.add(tent, day(30), day(32)) is None)
c.coupon("TENOFF")
c.gift_card("CARD-1234")
order = place(c)
booked = [b for b in seen()["log"] if b.get("external_id") == str(order) or str(order) in str(b.get("number"))][-1:] or seen()["log"][-1:]
rent = sum(float(x["total"]) for b in booked[0]["bookings"] for x in b["lines"])
check("rental and products are together what was paid", abs(total(order) + rent - paid(c, order)) < 0.03, (total(order), rent, paid(c, order), last(order), booked))
check("the gift card is only on the products", lines(order)["giftcard"] == (-20.0, 0), last(order))

# ---- paying back a part
c = Customer(SHOP)
c.put(mug, 2)
order = place(c)
cost = paid(c, order)
admin.refund(order, 5)
check("a partial refund lowers the order", total(order) == round(cost - 5, 2) and last(order)["state"] == "paid", last(order))
admin.order(order, "refundorderoffline")

problems = [line for line in admin.log() if "onciar" in line and "Warning" not in line and "Error 404" not in line]
check("nothing wrong in the log", not problems, problems)
print("OK")
