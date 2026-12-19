"""Exercise the read-only diagnostic against an isolated CI stack. Never use real keys."""
from pathlib import Path
import secrets
import subprocess
import tempfile

group = str(secrets.randbelow(900_000_000) + 100_000_000)
path = Path("secrets/vk") / (group + ".token")
sample = secrets.token_hex(32)


def check(ident, expected, success=False):
    result = subprocess.run(
        ["bash", "ops/vk-key.sh", "--check", ident],
        capture_output=True, text=True, timeout=30, stdin=subprocess.DEVNULL)
    output = result.stdout + result.stderr
    assert sample not in output
    assert (result.returncode == 0) == success and expected in output, output


with tempfile.NamedTemporaryFile(dir=path.parent, mode="w") as tmp:
    tmp.write(sample)
    tmp.flush()
    # Publish a private file after the container has started, without replacing any existing file.
    path.hardlink_to(tmp.name)
    try:
        check(group, "OK:", True)
        path.chmod(0)
        check(group, "Ошибка открытия")
        path.chmod(0o600)
        check(group, "OK:", True)
    finally:
        path.unlink()
check(group, "Сверьте номер")
check("../invalid", "ЧИСЛОВОЙ_ID_ГРУППЫ")
print("PASS: VK key bind mount, container permissions, missing ID and redaction")
