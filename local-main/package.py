"""Builds local-main.zip, which the launcher carries inside itself and unpacks the first time someone plays on Localhost.

    python package.py <file>

Works on any system with Python and git. The zip holds Python, the libraries, BLRC-Main-Server-v1.40 (MIT license) and
local_main.py. Every download is checked against a SHA-256 or a commit id in this folder.
"""
import hashlib
import io
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
MAIN_URL = "https://github.com/Cevenaro/BLRC-Main-Server-v1.40"
MAIN_COMMIT = "5e9eaf8e18f19bdc195b261515d452d661f2e823"
PYTHON = "3.13.17"
PYTHON_URL = f"https://api.nuget.org/v3-flatcontainer/python/{PYTHON}/python.{PYTHON}.nupkg"
PYTHON_SHA256 = "dce409744b088f94c6e37ba41f8100c384c27e029e843237364c602d30d475e5"
# Parts of Python a server never uses.
LEFT_OUT = ("include/", "libs/", "Lib/test/", "Lib/idlelib/", "Lib/tkinter/", "Lib/turtledemo/", "Lib/ensurepip/",
            "Lib/site-packages/", "Lib/venv/", "Lib/pydoc_data/", "DLLs/_test", "DLLs/_tkinter", "DLLs/tcl", "DLLs/tk",
            "pythonw.exe")
STAMP = (2026, 1, 1, 0, 0, 0)       # the same input gives the same zip


def python_files() -> dict[str, bytes]:
    with urllib.request.urlopen(PYTHON_URL, timeout=120) as answer:
        package = answer.read()
    if hashlib.sha256(package).hexdigest() != PYTHON_SHA256:
        raise SystemExit("the Python package does not match its SHA-256")
    files = {}
    with zipfile.ZipFile(io.BytesIO(package)) as archive:
        for name in archive.namelist():
            rel = name.removeprefix("tools/")
            if name.startswith("tools/") and not name.endswith("/") and not rel.startswith(LEFT_OUT):
                files[f"python/{rel}"] = archive.read(name)
    # Python only looks in these folders, never at PATH or PYTHONPATH.
    files["python/python313._pth"] = b"Lib\nDLLs\n.\n..\\app\n..\\app\\libraries\n"
    return files


def libraries(tmp: Path) -> dict[str, bytes]:
    subprocess.run([sys.executable, "-m", "pip", "download", "-q", "--disable-pip-version-check", "--no-deps",
                    "--platform", "win_amd64", "--python-version", "3.13", "--implementation", "cp",
                    "--only-binary=:all:", "--require-hashes", "-d", tmp, "-r", HERE / "requirements.txt"], check=True)
    files = {}
    for wheel in sorted(tmp.glob("*.whl")):
        with zipfile.ZipFile(wheel) as archive:
            files |= {f"app/libraries/{name}": archive.read(name) for name in archive.namelist() if not name.endswith("/")}
    return files


def main_server(tmp: Path) -> dict[str, bytes]:
    def git(*args: str) -> None:
        subprocess.run(["git", "-C", tmp, "-c", "core.autocrlf=false", *args], check=True)

    git("init", "-q")
    git("fetch", "-q", "--depth", "1", MAIN_URL, MAIN_COMMIT)
    git("checkout", "-q", MAIN_COMMIT)
    files = {f"app/{path.relative_to(tmp).as_posix()}": path.read_bytes()
             for folder in ("blr", "sql") for path in (tmp / folder).rglob("*") if path.is_file()}
    return files | {"LICENSE": (tmp / "LICENSE").read_bytes(), "app/local_main.py": (HERE / "local_main.py").read_bytes()}


def main() -> None:
    target = Path(sys.argv[1])
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        wheels, repository = Path(tmp, "wheels"), Path(tmp, "main")
        wheels.mkdir()
        repository.mkdir()
        files = python_files() | libraries(wheels) | main_server(repository)
    target.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for name in sorted(files):
            info = zipfile.ZipInfo(name, STAMP)
            info.compress_type = zipfile.ZIP_DEFLATED
            archive.writestr(info, files[name])
    print(f"{target}  {target.stat().st_size / 1e6:.1f} MB  {len(files)} files")


if __name__ == "__main__":
    main()
