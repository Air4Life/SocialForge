"""End-to-end check for an isolated CI stack. Uses disposable records."""
import http.cookiejar
import json
import os
import time
import urllib.request
from urllib.error import HTTPError
from datetime import datetime, timezone, timedelta

base = "http://127.0.0.1:8787"
http = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))


def call(path, body=None, expected=200, client=True):
    headers = {"Content-Type": "application/json"}
    if client:
        headers["X-SocialForge"] = "1"
    req = urllib.request.Request(base + "/api/" + path,
                                 None if body is None else json.dumps(body).encode(), headers)
    try:
        response = http.open(req, timeout=10)
    except HTTPError as exc:
        response = exc
    with response:
        assert response.status == expected, (path, response.status, expected)
        raw = response.read()
        if raw and expected < 400:
            return json.loads(raw)


with http.open(base + "/", timeout=10) as page:
    assert b"<sf-root" in page.read()
call("communities", expected=401)
call("login", {"password": "no"}, 403, client=False)
call("login", {"password": "no"}, 401)
call("login", {"password": os.environ["OWNER_PASSWORD"]}, 204)
assert call("communities") == []
entry = {"name": "Demo", "vkId": 12345, "goal": 10000}
key = call("communities", entry, 201)["id"]
call("communities", entry, 409)
other = call("communities", dict(entry, vkId=None), 201)["id"]
url = "communities/" + key
call(url + "/schedule", {"hours": 3}, 400)
assert call(url + "/schedule", {"hours": 1})["nextCheck"]
assert call(url + "/schedule", {"hours": 0})["nextCheck"] is None
when = datetime.now(timezone.utc) + timedelta(hours=24)
draft = {"body": "Hello", "plannedAt": when.isoformat()}
post = call(url + "/posts", draft)
route = "/posts/" + post["id"] + "/state"
call("communities/" + other + route, {"state": "review"}, 404)
call(url + route, {"state": "approved"}, 409)
for state in ["review", "approved"]:
    assert call(url + route, {"state": state})["state"] == state
assert call("communities/" + other)["posts"] == []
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
call("communities", expected=401)
print("PASS: login, isolation, content states, schedule and worker")
