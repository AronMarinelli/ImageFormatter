import base64
import hmac
from pathlib import Path

answers = []
for message in [
    "/",
    "/A/~?a=1&b=2",
    "/A/~?a=1%26b%3D2",
    "/%C3%A9/%F0%9F%8C%8D?preset=a%20b%2Bc%E1%BA%9E",
    "/%C3%A9/%F0%9F%8C%8D?q=a%20b%2Bc&%E1%BA%9E=%2F",
    "/?max-width=10&max_height=20",
]:
    digest = hmac.digest(bytes(range(32)), ("v1\n" + message).encode("ascii"), "sha256")
    signature = base64.urlsafe_b64encode(digest).decode().rstrip("=")
    answers.append(f"{message} {signature}\n")

Path(__file__).with_name("answers.txt").write_bytes("".join(answers).encode("ascii"))
