![Conciar for nopCommerce](.github/banner.jpg)

# Conciar for nopCommerce

Sell and rent out in a nopCommerce shop what you have in [Conciar](https://conciar.com): one stock, one calendar, and every order in one place.

**[Download the newest version](https://github.com/conciar/nopcommerce-plugin/releases/latest/download/Misc.Conciar.zip)**, then upload it in nopCommerce under Configuration → Local plugins → Upload plugin or theme. Restart when it asks, press Install on "Conciar", apply the changes, and choose Configure to connect.

For nopCommerce 5.00. Selling needs the Store package in Conciar, renting out the Rental package.

Everything else about Conciar is on **[docs.conciar.com](https://docs.conciar.com)**.

## What it does

Selling:

| | |
| --- | --- |
| Products | Come from Conciar, or go there: you choose who has them. With variants, prices, text, translations, categories, brand and pictures. Every hour, or with "Sync now" |
| Stock | One stock for the till and the shop. Shared every five minutes, and looked up again just before an order is placed |
| Orders | A paid order goes to Conciar with its customer, and again when it changes, is cancelled or is refunded |
| Shipments | What you ship in Conciar is marked as shipped here, and nopCommerce mails the customer the tracking number |
| Coupons and gift cards | Those of Conciar can be used in the cart. They are taken at the moment the order is placed, so a gift card can't be spent twice |

Renting out:

| | |
| --- | --- |
| Products | What can be booked online in Conciar becomes a rental product, with price, text, picture and category. Every hour, or with "Sync now" |
| Calendar | Days on which nothing is free can't be chosen on the product page |
| Price | Conciar's price for the chosen period, week rates included |
| Orders | An order is a booking in Conciar at once. Before the order is placed the items are held, so two customers can't get the same one |
| Changes | Paid, cancelled and refunded go to Conciar. Picked up, returned, moved and cancelled in Conciar appear as notes on the order, within five minutes |
| Deposit | Shown on the product page, and paid at pickup. Never part of the order |

Products and rentals can be in one order. Conciar then gets both an order and a booking, each with its own part of the price.

## Good to know about selling

- **Who has the products.** The settings ask. With "Conciar", its products are made and kept up to date
  here, and one it stops selling goes offline. With "This shop" it is the other way round. Until you
  choose, no products or stock are shared.
- **Products that exist on both sides** are linked by SKU, so nothing is made twice.
- **Stock you change by hand** is passed on as the difference, whichever side has the products. Products
  with stock in more than one warehouse here are linked, but their stock isn't shared.
- **When an order goes to Conciar:** once it is paid, or once you process or ship it unpaid (bank
  transfer, cash on delivery). Its stock is kept apart from the moment it is placed.
- **Coupons** appear in nopCommerce as a discount and **gift cards** as a gift card of its own, both made by
  the plugin and worth nothing without it. Change them in Conciar. The shop's own discounts and gift
  cards keep working next to them.
- **A gift card that is worth less than the customer last saw** stops the order once, with a message, so
  nobody pays another amount than was on the screen. If Conciar can't be reached, an order with one of
  its codes is refused; other orders go on.
- **Coupons need discounts to be on:** Catalog settings → Performance → Ignore discounts must be off.
- **Orders from before connecting** aren't sent, except those still waiting for payment.

## Good to know about both

- **Currency.** The primary store currency has to be the one of the business in Conciar.
- **Tax.** Prices in Conciar include VAT. The plugin works out what to save in a shop that keeps its
  prices without. The tax rates have to exist in nopCommerce.
- **If Conciar can't be reached**, orders and changes are sent later. Until then they are listed on the
  settings page.

## Good to know about renting out

- **Times.** nopCommerce rents per day, Conciar per hour. The pickup and return time in the settings make
  a period out of the days a customer chooses: 12 to 14 January is 12 January 09:00 to 14 January 17:00.
- **Tax.** The customer pays Conciar's price, whatever the tax settings of the shop are. The tax category
  in the settings decides how much of it is tax, so choose one with the same rate as in Conciar.
- **What belongs to whom.** Price and whether it can be booked come from Conciar at every sync. Name, text,
  picture and category are the shop's once the product exists. Discounts, tier prices and price lists of
  nopCommerce count on top of, or instead of, Conciar's price.
- **Products that exist already** are linked by SKU, only if "Is rental" is on for them.
- **If Conciar can't be reached**, no rental can be ordered. The rest of the shop works on.
- **An order cancelled in Conciar** gives a note on the order. Cancelling it here and paying back is up to the merchant.
- **Not passed on:** changing the rental lines of an order afterwards. Change the booking in Conciar as well.
- **A partial refund** keeps the booking. Conciar is told the amount, except when the order has other
  products in it too: then a note on the order says so.
- **A payment page that a customer leaves** keeps its booking until the order is cancelled.
- **Disconnecting** closes the linked rentals until the shop is connected again.

## Code

In `src/Nop.Plugin.Misc.Conciar`:

| Folder | What it does |
| --- | --- |
| `Services` | `ConciarApi` and `ConciarAccount`: signing in (OAuth 2, authorization code with PKCE), encrypted tokens, API calls. `ConciarCatalogue`: products. `ConciarRentals`: price and availability. `ConciarOrders`: holding, sending, and changes coming back. `ConciarGoods`: the sync of what is sold, with `ConciarImporter`, `ConciarExporter` and `ConciarStock`. `ConciarSales`: orders and shipments. `ConciarVouchers`: coupons and gift cards. `ConciarSums`: which part of an order's price is for rentals |
| `Infrastructure` | `Interceptors`: stand in front of nopCommerce's price, cart, order, discount and gift card services, and only change what is about Conciar. `EventConsumer`: what happens to orders |
| `Components`, `Views` | The calendar on the product page, and the settings page |
| `Controllers` | The settings page, signing in, and the data for the calendar |

An order is sent as a whole each time it changes, so sending one twice does no harm.

## Development

Set `CONCIAR_API_URL` in the environment of the shop to use another API, such as `http://localhost:8095`.
The API accepts `http://` shops only on localhost, `*.localhost` and `*.test`.

## Tests and releases

Only Docker is needed. This builds the zip, installs it in a real nopCommerce and uses it, with a
pretended Conciar (`tests/conciar.py`):

    scripts/build.sh v0.0.0
    tests/smoke.sh 5.00.2 postgres goods    # or mysql, sqlserver; or money, rentals

Branch from `develop` and open the pull request against it. `main` is what is released: it takes
`develop`, or a `hotfix/...` branch made from `main`. Merge with a merge commit, not a squash: the next
version number is worked out from the separate commit messages (`scripts/next-version.sh`).
