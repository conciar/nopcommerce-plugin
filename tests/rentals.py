"""Renting out, in a real shop with a pretended Conciar. Started by smoke.sh."""
import json

from shop import Admin, Browser, Customer, day, text, wait
from start import SHOP, admin, check, conciar, seen

# ---- products
status, page = admin.conciar("Sync")
check("the tent becomes a product", "Synced 1 rental item(s)." in page and "For rent" in page, page[:900])
customer = Customer(SHOP)
tent, page = customer.product("party-tent")
check("with its text, safely", "Fits &lt;30&gt; people" in page)
check("price per day and deposit", "$100.00 per 1 day(s)" in text(page) and "Deposit: $75.00" in text(page) and "from 09:00" in text(page), text(page)[:1500])
admin.conciar("Sync")
check("syncing again makes no second one", admin.request("/party-tent-2")[0] == 404)

# ---- price and calendar
# 09:00 to 17:00 three days later is a fourth day
price = customer.price(tent, day(10), day(13))
check("the price is what Conciar says", price == "$399.00", price)
check("without a login, the calendar is there", json.loads(customer.get(f"/conciar/month/{tent}/{day(10):%Y-%m}"))[str(day(10))] == 2)
check("but not for odd months or other products", {customer.request(f"/conciar/month/{tent}/1999-01")[0], customer.request(f"/conciar/month/99999/{day(10):%Y-%m}")[0]} == {404})

# ---- cart and order
check("three don't fit", "Only 2 × Party tent" in (customer.add(tent, day(10), day(12), 3) or ""))
check("two do", customer.add(tent, day(10), day(12), 2) is None)
check("and then no more", "Only 2" in (customer.add(tent, day(11), day(12)) or ""))
other = Customer(SHOP)
check("someone else can still put it in the cart", other.add(tent, day(10), day(12)) is None)

order = customer.checkout()
check("the order is placed", isinstance(order, int), order)
states = [(o["state"], o["bookings"][0]["lines"]) for o in seen()["log"]]
check("held before it was placed", [s for s, _ in states] == ["held", "placed"], states)
check("at the price of the shop", all(lines == [{"item": 7, "quantity": 2, "total": "598.00"}] for _, lines in states), states)
check("with a note", any("booked as R-1" in n for n in admin.notes(order)), admin.notes(order))
refused = other.checkout()
check("the other customer is refused at checkout", "already booked" in str(refused), refused)

admin.order(order, "markorderaspaid")
check("paid is told", seen()["log"][-1]["state"] == "paid", seen()["log"][-1])
key = seen()["log"][-1]["key"]
orders = seen()["orders"]
orders[key]["status"] = "out"
conciar(orders=orders, changes=[key])
admin.conciar("Sync")
check("picked up becomes a note", any("is with the customer" in n for n in admin.notes(order)), admin.notes(order))
orders[key]["status"] = None
conciar(orders=orders)
admin.order(order, "refundorderoffline")
last = seen()["log"][-1]
check("a refund cancels the rental", last["state"] == "cancelled" and float(last["refunded"]) > 0, last)

# ---- Conciar can't be reached
third = Customer(SHOP)
check("free again", third.add(tent, day(10), day(12)) is None)
conciar(down=True)
stopped = third.checkout()
check("no order without Conciar", "can't be booked right now" in str(stopped), stopped)
conciar(down=False)
order = wait("Conciar being asked again", lambda: (lambda o: o if isinstance(o, int) else None)(third.checkout()), 90)
conciar(down=True)
admin.order(order, "cancelorder")
check("a change it missed", "Orders Conciar doesn't know yet" in text(admin.get(Admin.CONCIAR)))
conciar(down=False)
admin.conciar("Sync")
check("is told later", seen()["log"][-1]["state"] == "cancelled" and "doesn't know yet" not in text(admin.get(Admin.CONCIAR)))

conciar(price="odd")
answer = Customer(SHOP).add(tent, day(30), day(32))
check("a price that can't be read is never a free rental", "can't be booked right now" in str(answer), answer)
conciar(price=None)

# ---- not offered any more
conciar(offered=False)
admin.conciar("Sync")
# nopCommerce itself keeps showing the page of an unpublished product, as "discontinued"
answer = Customer(SHOP).add(tent, day(30), day(32))
check("gone when Conciar stops offering it", "/party-tent" not in Browser(SHOP).get("/tents") and answer, answer)
conciar(offered=True)
admin.conciar("Sync")
check("and back again", "/party-tent" in Browser(SHOP).get("/tents") and Customer(SHOP).add(tent, day(30), day(32)) is None)

# ---- the end
problems = [line for line in admin.log() if "onciar" in line and "Warning" not in line and "Error 404" not in line]
check("nothing wrong in the log", not problems, problems)
admin.conciar("Disconnect")
check("no rentals after disconnecting", "can't be booked right now" in str(Customer(SHOP).add(tent, day(20), day(22))))
admin.plugin("Uninstall", "uninstall-plugin-link-Misc.Conciar")
check("uninstalls, and the shop goes on", Customer(SHOP).request("/party-tent")[0] == 200 and admin.request(Admin.CONCIAR)[0] == 404)
print("OK")
