"""End-to-end check for an isolated CI stack. Uses disposable records."""
import http.cookiejar
import json
import os
import time
import urllib.request
from html.parser import HTMLParser
from urllib.error import HTTPError
from urllib.parse import urljoin, urlparse, parse_qs
from datetime import datetime, timezone, timedelta

base = "http://127.0.0.1:8787"
http = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


def call(path, body=None, expected=200, client=True, method=None):
    headers = {"Content-Type": "application/json", "Origin": base}
    if client:
        headers["X-SocialForge"] = "1"
    req = urllib.request.Request(base + "/api/" + path,
                                 None if body is None else json.dumps(body).encode(), headers, method=method)
    try:
        response = http.open(req, timeout=10)
    except HTTPError as exc:
        response = exc
    with response:
        assert response.status == expected, (path, response.status, expected)
        raw = response.read()
        if raw and expected < 400:
            return json.loads(raw)


class Stylesheets(HTMLParser):
    def __init__(self):
        super().__init__()
        self.urls = []

    def handle_starttag(self, tag, attrs):
        link = dict(attrs)
        if tag == "link" and link.get("rel") == "stylesheet":
            # Nginx CSP disallows inline JS, including print-to-screen onload tricks.
            assert "onload" not in link and link.get("media", "all") in ("all", "screen"), link
            self.urls.append(urljoin(base + "/", link["href"]))


styles = Stylesheets()
with http.open(base + "/", timeout=10) as page:
    html = page.read().decode()
    assert "<sf-root" in html
    styles.feed(html)
assert styles.urls, "Missing stylesheet link"
css = b""
for url in styles.urls:
    assert url.startswith(base + "/"), url
    with http.open(url, timeout=10) as asset:
        assert asset.headers.get_content_type() == "text/css", url
        css += asset.read()
for selector in (b".signin", b".rail", b".kpi"):
    assert selector in css, selector
for name in ("goal.svg", "mark.svg"):
    with http.open(base + "/" + name, timeout=10) as asset:
        assert asset.headers.get_content_type() == "image/svg+xml" and b"<svg" in asset.read(), name
try:
    http.open(base + "/missing-stylesheet.css", timeout=10)
except HTTPError as exc:
    assert exc.code == 404
else:
    raise AssertionError("Missing stylesheets must not return the application HTML")
print("PASS: stylesheet links, CSS, SVG and missing asset handling")

call("communities", expected=401)
call("vk/status", expected=401)
call("generators/chatgpt/status", expected=401)
call("generators/chatgpt/generate", {}, expected=401)
with http.open(base + "/auth/callback", timeout=10) as page:
    assert b"<sf-root" in page.read() and page.headers["Referrer-Policy"] == "no-referrer"
call("vk/start", {}, expected=401)
with http.open(base + "/vk/callback", timeout=10) as page:
    assert b"<sf-root" in page.read()
call("login", {"password": "no"}, 403, client=False)
call("login", {"password": "no"}, 401)
call("login", {"password": os.environ["OWNER_PASSWORD"]}, 204)
assert call("communities") == []
assert call("vk/status")["connected"] is False
assert call("generators/chatgpt/status")["profiles"] == []
call("generators/chatgpt/start", {}, 403, client=False)
start = urlparse(call("generators/chatgpt/start", {"profile": None})["url"])
assert start.hostname == "auth.openai.com"
args = parse_qs(start.query)
assert args["redirect_uri"] == [base + "/auth/callback"]
call("generators/chatgpt/callback", {"state": args["state"][0], "error": "access_denied"}, 400)
missing = {"profile": "12345678-1234-1234-1234-123456789abc"}
call("generators/chatgpt/models", missing, 400)
call("generators/chatgpt/generate", dict(missing, prompt="demo", model="demo"), 400)
assert call("generators/chatgpt/status")["profiles"] == []
print("PASS: ChatGPT owner access, callback and declined consent without real credentials")
call("vk/start", {}, 403, client=False)
call("vk/start", {}, 400)
call("vk/groups", {}, 400)
entry = {"name": "Demo", "vkId": 12345, "goal": 10000}
key = call("communities", entry, 201)["id"]
call("communities", entry, 409)
other = call("communities", dict(entry, vkId=None), 201)["id"]
url = "communities/" + key
call(url + "/analytics?from=2025-01-02&to=2025-01-01", expected=400)
call(url + "/analytics?from=2023-01-01&to=2025-01-01", expected=400)
call(url + "/analytics?from=2025-01-01&to=2025-01-02", expected=404)
insights = "generators/chatgpt/insights/" + key
assistant = "generators/chatgpt/assistant/" + key
assert call(assistant + "/analytics") == {"memory": "", "items": [], "more": False, "reports": []}
knowledge = call(assistant + "/knowledge")
assert knowledge["items"] == [] and knowledge["profile"]["name"] == "Demo" and knowledge["profile"]["wall"] == []
call(assistant + "/analytics/send", dict(missing, message="test", model="demo", report=other), 400)
call(assistant + "/memory", {}, 403, client=False)
assert call(assistant + "/memory", dict(value="Сима", original=""))["memory"] == "Сима"
call(assistant + "/memory", dict(value="stale", original=""), 400)
assert call(assistant + "/content")["memory"] == "Сима"
assert call("generators/chatgpt/assistant/" + other + "/content")["memory"] == ""
assert call(assistant + "/memory", dict(value="", original="Сима"))["memory"] == ""
assert call(assistant + "/analytics/clear", {})["deleted"] == 0
assert call(insights) == []
call(insights, {}, 403, client=False)
writing = url + "/writing"
initial = call(writing)
assert not initial["settings"]["useHistory"] and initial["excerpts"] == []
profile = dict(initial["settings"], topic="  Дом  ", examples="Пример", useHistory=True, defaultModel="demo")
call(writing, profile, 403, client=False, method="PUT")
call(writing, dict(profile, examples="a"*4001), 400, method="PUT")
saved = call(writing, profile, method="PUT")
assert saved["settings"]["topic"] == "Дом" and call(writing) == saved
call(writing, profile, 409, method="PUT")
assert call("communities/" + other + "/writing") == initial
assert all("writingJson" not in item for item in call("communities"))
print("PASS: writing profile persistence, isolation, request validation and optimistic concurrency")
call("vk/" + key + "/mode", {"mode": "auto"}, 400)
assert call(url)["community"]["vk"] is None
call(url + "/schedule", {"hours": 3}, 400)
assert call(url + "/schedule", {"hours": 1})["nextCheck"]
assert call(url + "/schedule", {"hours": 0})["nextCheck"] is None
when = datetime.now(timezone.utc) + timedelta(hours=24)
draft = {"body": "Hello", "plannedAt": when.isoformat()}
assert call("vk/" + key + "/rivals") == []
call("vk/" + key + "/rivals", dict(vkId=12345, action="add"), 400)
assert call("generators/chatgpt/research/" + key) == []
assert call(url + "/growth") == []
call(url + "/growth", dict(reportId=other,kind="action",position=0,due="2099-01-01",metric="views",days=7), 400)
call(url + "/posts", dict(draft, growthId=other), 409)
post = call(url + "/posts", draft)
route = "/posts/" + post["id"] + "/state"
call("communities/" + other + route, {"state": "review"}, 404)
call(url + route, {"state": "approved"}, 409)
for state in ["review", "approved"]:
    assert call(url + route, {"state": state})["state"] == state
assert call("communities/" + other)["posts"] == []
call("vk/" + key + "/posts/" + post["id"], {"action":"publish","vkId":12345}, 400)
assert call(url)["posts"][0]["delivery"] == "none"
assert call(writing)["excerpts"] == []
# Exercise the authenticated DELETE route through Nginx at every editorial stage.
for transitions in ([], ["review"], ["review", "approved"]):
    disposable = call(url + "/posts", draft)
    path = "/posts/" + disposable["id"]
    for state in transitions:
        disposable = call(url + path + "/state", {"state": state})
    call(url + path, expected=403, client=False, method="DELETE")
    call("communities/" + other + path, expected=404, method="DELETE")
    call(url + path + "?delivery=queued", expected=409, method="DELETE")
    if transitions:
        call(url + path + "?state=draft&delivery=none", expected=409, method="DELETE")
    call(url + path + "?state=" + disposable["state"] + "&delivery=none", expected=204, method="DELETE")
    call(url + path, expected=404, method="DELETE")
    assert [p["id"] for p in call(url)["posts"]] == [post["id"]]
print("PASS: delete draft, review and approved posts, stale view, isolation and request header")
call(url + "/trash", {"days": 0}, 400)
call(url + "/trash", {"days": 30}, 403, client=False)
call(url + "/trash", {"days": 30}, 204)
removed = call("communities/trash")[0]
assert removed["id"] == key and "vk" not in removed and "posts" not in removed
call(url, expected=404)
call(url + route, {"state": "draft"}, 404)
call("communities", entry, 409)
confirm = dict(trashId=removed["trashId"], name=entry["name"])
call(url + "/purge", dict(confirm, name="wrong"), 409)
call(url + "/restore", confirm, 204)
call(url + "/purge", confirm, 409)
assert call(url)["posts"][0]["id"] == post["id"]
assert call(writing) == saved
second = "communities/" + other
call(second + "/trash", {"days": 1}, 204)
call(second + "/purge", confirm, 409)
confirm["trashId"] = call("communities/trash")[0]["trashId"]
call(second + "/purge", confirm, 403, client=False)
call(second + "/purge", confirm, 204)
call(second + "/restore", confirm, 409)
assert call("communities/trash") == []
print("PASS: trash confirmation, restore, immediate deletion and active group protection")
job = call(url + "/checks", {}, 202)
for _ in range(35):
    result = call(url)["checks"][0]
    if result["finishedAt"]:
        assert result["id"] == job["id"] and result["approved"] == 1 and result["waiting"] == 0
        break
    time.sleep(1)
else:
    raise RuntimeError("The worker did not finish in time")
call("logout", {}, 204)
call(url + "/posts/" + post["id"], expected=401, method="DELETE")
call("communities", expected=401)
print("PASS: login, isolation, content states, schedule and worker")
