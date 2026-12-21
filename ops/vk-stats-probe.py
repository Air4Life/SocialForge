"""One read-only VK request. Run from the checkout with python3 ops/vk-stats-probe.py GROUP_ID."""
import http.client
import json
import re
import subprocess
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from urllib.parse import urlencode

if len(sys.argv) != 2 or not re.fullmatch(r"[1-9][0-9]{0,15}", sys.argv[1]):
    sys.exit("Использование: python3 ops/vk-stats-probe.py ЧИСЛОВОЙ_ID_ГРУППЫ")
group = sys.argv[1]

# Use the API's actual mount and UID. Keep the key out of argv, environment and diagnostics.
try:
    key = subprocess.run(
        ["docker", "compose", "exec", "-T", "api", "sh", "-ec",
         'f="/run/socialforge/vk/$1.token"; [ ! -L "$f" ] && [ -f "$f" ] && head -c 8193 "$f"',
         "sh", group],
        cwd=Path(__file__).resolve().parents[1], capture_output=True, check=True, timeout=15
    ).stdout.strip()
    if not re.fullmatch(rb"[!-~]{1,8192}", key):
        raise ValueError()
except (OSError, ValueError, subprocess.SubprocessError):
    sys.exit(f"Ключ группы недоступен. Проверьте командой bash ops/vk-key.sh --check {group}")

end = datetime.now(timezone(timedelta(hours=3))).replace(hour=0, minute=0, second=0, microsecond=0)
start = end - timedelta(days=1)
method = "partnerStats.getGeneralStatsByPeriod"
print(f"{method} · v5.199 · группа {group} · {start:%d.%m.%Y} МСК")
body = urlencode(dict(owner_id="-"+group, timestamp_from=int(start.timestamp()),
                      timestamp_to=int(end.timestamp())-1, interval="day", filters="owner",
                      v="5.199", access_token=key))
conn = http.client.HTTPSConnection("api.vk.com", timeout=20)
try:
    conn.request("POST", "/method/"+method, body, {"Content-Type": "application/x-www-form-urlencoded"})
    reply = conn.getresponse()
    print("HTTP", reply.status)
    result = json.loads(reply.read(1_048_576))
except (OSError, http.client.HTTPException):
    sys.exit("Ошибка соединения с api.vk.com. Ответ метода не получен.")
except (ValueError, RecursionError):
    sys.exit("Ответ не удалось разобрать как JSON.")
finally:
    conn.close()

# Never print raw responses, including error.request_params or error_msg.
if not isinstance(result, dict):
    sys.exit("Неожиданный формат ответа ВК.")
if "error" in result:
    error = result["error"]
    code = error.get("error_code") if isinstance(error, dict) else None
    sys.exit(f"Ошибка ВК {code}" if type(code) is int else "ВК вернул ошибку без числового кода.")
if reply.status != 200:
    sys.exit("Нет подтверждения от ВК.")
rows = result.get("response")
if isinstance(rows, dict):
    rows = next((rows[k] for k in ("items", "stats", "periods", "data") if isinstance(rows.get(k), list)), None)
if not isinstance(rows, list):
    sys.exit("В ответе нет ожидаемого списка периодов.")
if not rows:
    sys.exit("ВК вернул пустой список. Получение показателей пока не подтверждено.")

def number(obj, field):
    value = obj.get(field) if isinstance(obj, dict) else None
    return value if type(value) is int else "—"

for row in rows:
    owner = row.get("owner") if isinstance(row, dict) else None
    if isinstance(owner, dict):
        values = [number(owner.get("reach"), "all"), number(owner.get("views"), "all"),
                  number(owner, "subscribe_action"), number(owner, "unsubscribe_action")]
        if any(v != "—" for v in values):
            print("Получены данные ВК. Охват {} · просмотры {} · подписки {} · отписки {}".format(*values))
            break
else:
    sys.exit("ВК вернул периоды без распознанных показателей owner.")
