"""A new shop with the plugin in it, connected to a pretended Conciar."""
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

from shop import Admin, Browser, text, token

SHOP, CONCIAR = "http://shop.test", "http://conciar.test:8095"


def seen():
    return json.load(urllib.request.urlopen(CONCIAR + "/_seen"))


def conciar(**what):
    urllib.request.urlopen(urllib.request.Request(CONCIAR + "/_set", json.dumps(what).encode()))


def check(what, ok, detail=""):
    print(("ok    " if ok else "FAIL  ") + what, "" if ok else detail, flush=True)
    if not ok and "SOFT" not in os.environ:
        raise SystemExit(1)


admin = Admin(SHOP)
admin.install({"DataProvider": sys.argv[1], "ServerName": "database", "DatabaseName": "nop", "Username": sys.argv[2], "Password": Admin.PASSWORD})
admin.login()
admin.add_plugin("/dist/Misc.Conciar.zip")
check("the plugin installs", "Connect to Conciar" in admin.get(Admin.CONCIAR))

# ---- connecting
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *_):
        return None


def begin():
    """Presses Connect, and gives where the shop sends the merchant."""
    page = admin.get(Admin.CONCIAR)
    opener = urllib.request.build_opener(NoRedirect, urllib.request.HTTPCookieProcessor(admin.jar))
    try:
        opener.open(SHOP + "/Admin/Conciar/Connect", urllib.parse.urlencode({"__RequestVerificationToken": token(page)}).encode())
    except urllib.error.HTTPError as e:
        return dict(urllib.parse.parse_qsl(urllib.parse.urlparse(e.headers["Location"]).query))
    raise SystemExit("Connect did not redirect")


login = begin()
check("connecting uses PKCE", login["code_challenge_method"] == "S256" and login["scope"] == "nopcommerce", login)
status, _ = Browser(SHOP).request("/Admin/Conciar/Callback?code=x&state=" + login["state"])
check("a stranger can't finish signing in", seen()["token"] == 0)
admin.get("/Admin/Conciar/Callback?code=x&state=wrong")
check("nor can another sign-in", seen()["token"] == 0)
page = text(admin.get("/Admin/Conciar/Callback?code=x&state=" + login["state"]))
check("the merchant can", "Connected to Tents & Co" in page, page[:600])
