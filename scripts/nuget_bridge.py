"""Loopback-only NuGet transport for Windows sandboxes without Schannel credentials.

Upstream HTTPS certificate verification remains enabled. No credentials, uploads,
arbitrary hosts or filesystem paths are accepted. Normal builds use nuget.org.
"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.error import HTTPError
import argparse
import json
import os
import re
import tempfile
import urllib.request

FLAT_PATH_PATTERN = re.compile(
    r"/flat/[a-z0-9._-]+/(?:index.json|[a-z0-9._-]+/[a-z0-9._-]+\.(?:nupkg|nuspec|sha512))"
)


def resolve_cache_target(cache_dir: Path, request_path: str):
    key = request_path.removeprefix("/flat/")
    parts = key.split("/")
    if any(part in ("", ".", "..") for part in parts):
        return None
    cache_root = cache_dir.resolve()
    target = (cache_root / key).resolve()
    if target == cache_root or not target.is_relative_to(cache_root):
        return None
    return key, target


def write_bytes_atomic(target: Path, payload: bytes) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    temp_path = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="wb",
            dir=target.parent,
            prefix=f".{target.name}.",
            suffix=".tmp",
            delete=False,
        ) as temp_file:
            temp_path = Path(temp_file.name)
            temp_file.write(payload)
        try:
            os.replace(temp_path, target)
        except PermissionError:
            # Another thread may have already cached this immutable artifact while a reader holds it.
            if not target.is_file():
                raise
    finally:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)


class NuGetBridgeServer(ThreadingHTTPServer):
    def __init__(self, server_address, handler_class, cache_dir: Path):
        self.cache_dir = cache_dir.resolve()
        super().__init__(server_address, handler_class)


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/index.json":
            payload = json.dumps(
                {
                    "version": "3.0.0",
                    "resources": [
                        {
                            "@id": f"http://127.0.0.1:{self.server.server_port}/flat/",
                            "@type": "PackageBaseAddress/3.0.0",
                        }
                    ],
                }
            ).encode()
        elif FLAT_PATH_PATTERN.fullmatch(self.path):
            resolved = resolve_cache_target(self.server.cache_dir, self.path)
            if resolved is None:
                self.send_error(400)
                return
            key, target = resolved
            try:
                if target.is_file():
                    payload = target.read_bytes()
                else:
                    with urllib.request.urlopen(
                        "https://api.nuget.org/v3-flatcontainer/" + key,
                        timeout=120,
                    ) as response:
                        payload = response.read()
                    write_bytes_atomic(target, payload)
            except HTTPError as error:
                self.send_error(error.code)
                return
            except Exception as error:
                print(f"Upstream failure: {key}: {error}", flush=True)
                self.send_error(502)
                return
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", "application/json" if self.path.endswith("json") else "application/octet-stream")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, format, *values):
        pass


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=18761)
    args = parser.parse_args()
    cache = Path(__file__).resolve().parents[1] / ".tools" / "nuget-transport"
    cache.mkdir(parents=True, exist_ok=True)
    server = NuGetBridgeServer(("127.0.0.1", args.port), Handler, cache)
    print(f"NuGet bridge listening on loopback port {server.server_port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
