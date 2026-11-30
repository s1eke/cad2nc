"""Install the pinned build SDK locally; never used by the released application."""
from pathlib import Path
import hashlib
import json
import os
import shutil
import tempfile
import urllib.request
import zipfile

METADATA_TIMEOUT_SECONDS = 60
DOWNLOAD_TIMEOUT_SECONDS = 120


def download_and_verify(url: str, destination: Path, expected_sha512: str) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    temp_path = None
    try:
        with urllib.request.urlopen(url, timeout=DOWNLOAD_TIMEOUT_SECONDS) as response:
            with tempfile.NamedTemporaryFile(
                mode="wb",
                dir=destination.parent,
                prefix=f".{destination.name}.",
                suffix=".tmp",
                delete=False,
            ) as temp_file:
                temp_path = Path(temp_file.name)
                shutil.copyfileobj(response, temp_file)
        with temp_path.open("rb") as archive_file:
            actual_sha512 = hashlib.file_digest(archive_file, "sha512").hexdigest().lower()
        if actual_sha512 != expected_sha512.lower():
            raise RuntimeError("SDK SHA512 verification failed")
        os.replace(temp_path, destination)
    finally:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    version = json.loads((root / "global.json").read_text())["sdk"]["version"]
    destination = root / ".tools" / "dotnet"
    if (destination / "sdk" / version).is_dir():
        print(f"SDK {version} already available: {destination}")
        raise SystemExit(0)
    with urllib.request.urlopen(
        "https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json",
        timeout=METADATA_TIMEOUT_SECONDS,
    ) as response:
        metadata = json.load(response)
    sdk = next(s for r in metadata["releases"] for s in r.get("sdks", [r["sdk"]]) if s["version"] == version)
    item = next(f for f in sdk["files"] if f["rid"] == "win-x64" and f["name"].endswith(".zip"))
    cache = root / ".tools" / "downloads"
    cache.mkdir(parents=True, exist_ok=True)
    archive = cache / f"dotnet-sdk-{version}-win-x64.zip"
    print(f"Downloading Microsoft .NET SDK {version}…", flush=True)
    download_and_verify(item["url"], archive, item["hash"])
    destination.mkdir(parents=True, exist_ok=True)
    destination_root = destination.resolve()
    with zipfile.ZipFile(archive) as bundle:
        for entry in bundle.infolist():
            target = (destination_root / entry.filename).resolve()
            if not target.is_relative_to(destination_root):
                raise RuntimeError("Unsafe SDK archive path")
        bundle.extractall(destination_root)
    print(f"Verified SDK installed: {destination}", flush=True)


if __name__ == "__main__":
    main()
