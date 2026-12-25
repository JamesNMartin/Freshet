"""Runs third-party search plugins for WinTorrent.

Plugins follow the widely used convention of one class per file, named after the file, with `name`, `url`,
`supported_categories` and `search(what, cat)`. They import `novaprinter` and `helpers`; both are provided here.

Every outgoing connection is carried by a proxy inside the application, so a search uses the VPN tunnel too.
Results are written as one JSON object per line.
"""
import gzip
import html
import importlib
import importlib.util
import io
import json
import os
import re
import socket
import sys
import tempfile
import threading
import traceback
import types
import urllib.error
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor

PROXY_PORT = int(os.environ.pop("WINTORRENT_PROXY_PORT"))
PROXY_TOKEN = os.environ.pop("WINTORRENT_PROXY_TOKEN")
for _name in ("http_proxy", "https_proxy", "all_proxy", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"):
    os.environ.pop(_name, None)
urllib.request.getproxies = lambda: {}

_output = sys.stdout
_output_lock = threading.Lock()
sys.stdout = sys.stderr  # a plugin's stray print must not corrupt the results


def emit(kind, **fields):
    with _output_lock:
        _output.write(json.dumps({"kind": kind, **fields}) + "\n")
        _output.flush()


# ---- Network -------------------------------------------------------------------------------------------------

_connect = socket.socket.connect


def _tunnelled_connect(self, address):
    if self.type & 0xF != socket.SOCK_STREAM or self.family not in (socket.AF_INET, socket.AF_INET6):
        raise OSError("Only TCP connections are available to search plugins")
    host, port = address[0], address[1]
    timeout = self.gettimeout()
    self.settimeout(timeout or 30)
    _connect(self, ("127.0.0.1", PROXY_PORT))
    self.sendall(f"CONNECT {host}:{port} HTTP/1.1\r\nProxy-Authorization: Bearer {PROXY_TOKEN}\r\n\r\n".encode("utf-8"))
    reply = b""
    while not reply.endswith(b"\r\n\r\n"):
        byte = self.recv(1)
        if not byte or len(reply) > 4096:
            raise ConnectionError("The connection was refused")
        reply += byte
    status = reply.split(b"\r\n", 1)[0].decode("latin-1").split(" ", 2)
    if status[1] != "200":
        raise ConnectionError(status[2] if len(status) > 2 else "The connection was refused")
    self.settimeout(timeout)


def _unresolved(host, port, family=0, type=0, proto=0, flags=0):
    """Names are resolved at the far end of the tunnel, never by this computer."""
    if isinstance(host, bytes):
        host = host.decode("ascii")
    return [(socket.AF_INET, socket.SOCK_STREAM, 6, "", (host, int(port or 0)))]


def _no_datagrams(*_args, **_kwargs):
    raise OSError("Only TCP connections are available to search plugins")


socket.socket.connect = _tunnelled_connect
socket.socket.connect_ex = _no_datagrams
socket.socket.sendto = _no_datagrams
socket.getaddrinfo = _unresolved
socket.gethostbyname = lambda host: host

# ---- Modules that plugins import -----------------------------------------------------------------------------

_UNITS = {"": 0, "K": 1, "M": 2, "G": 3, "T": 4, "P": 5}


def size_in_bytes(value):
    match = re.match(r"^\s*([\d.,]+)\s*([KMGTP]?)i?B?", str(value), re.IGNORECASE)
    if not match:
        return -1
    digits = match.group(1).replace(",", "")
    try:
        return int(float(digits) * 1024 ** _UNITS[match.group(2).upper()])
    except ValueError:
        return -1


def _number(value):
    try:
        return int(str(value).replace(",", "").strip() or -1)
    except ValueError:
        return -1


def pretty_printer(row):
    emit("result", engine=str(row.get("engine_url", "")), name=str(row.get("name", "")), link=str(row.get("link", "")), size=size_in_bytes(row.get("size", -1)),
         seeds=_number(row.get("seeds", -1)), leeches=_number(row.get("leech", -1)), page=str(row.get("desc_link", "")), date=_number(row.get("pub_date", -1)))


USER_AGENT = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0"


def _open(url, headers, data=None):
    if urllib.parse.urlsplit(url).scheme not in ("http", "https"):
        raise ValueError("Only web addresses can be opened")
    response = urllib.request.urlopen(urllib.request.Request(url, data, {"User-Agent": USER_AGENT, **headers}), timeout=30)
    body = response.read()
    if body[:2] == b"\x1f\x8b":
        with gzip.GzipFile(fileobj=io.BytesIO(body)) as unzipped:
            body = unzipped.read()
    return response, body


def retrieve_url(url, custom_headers=None, request_data=None, *_args, **_kwargs):
    try:
        response, body = _open(url, dict(custom_headers or {}), request_data)
    except (urllib.error.URLError, OSError) as error:
        print(f"{url}: {error}", file=sys.stderr)
        return ""
    text = body.decode(response.headers.get_content_charset() or "utf-8", "replace")
    return html.unescape(text)


def download_file(url, referer=None, *_args, **_kwargs):
    _, body = _open(url, {"Referer": referer} if referer else {})
    handle, path = tempfile.mkstemp(suffix=".torrent")
    with os.fdopen(handle, "wb") as file:
        file.write(body)
    return f"{path} {url}"


def _install_modules():
    printer = types.ModuleType("novaprinter")
    printer.prettyPrinter = pretty_printer
    printer.anySizeToBytes = size_in_bytes
    helpers = types.ModuleType("helpers")
    helpers.retrieve_url = retrieve_url
    helpers.download_file = download_file
    helpers.htmlentitydecode = html.unescape
    helpers.headers = {"User-Agent": USER_AGENT}
    sys.modules.update(novaprinter=printer, helpers=helpers)


# ---- Commands ------------------------------------------------------------------------------------------------


def load(folder, name):
    spec = importlib.util.spec_from_file_location(f"engines.{name}", os.path.join(folder, name + ".py"))
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return getattr(module, name)


def installed(folder):
    return sorted(f[:-3] for f in os.listdir(folder) if f.endswith(".py") and not f.startswith("_"))


def describe(folder):
    for name in installed(folder):
        try:
            plugin = load(folder, name)
            emit("plugin", id=name, name=str(getattr(plugin, "name", name)), url=str(getattr(plugin, "url", "")),
                 categories=sorted(getattr(plugin, "supported_categories", {"all": ""})))
        except BaseException as error:  # a broken plugin can raise anything, including SystemExit
            emit("broken", id=name, message=f"{type(error).__name__}: {error}")


def search(folder, names, category, query):
    def run(name):
        try:
            plugin = load(folder, name)()
            categories = getattr(plugin, "supported_categories", None)
            if category != "all" and categories is not None and category not in categories:
                return
            if categories is None:
                plugin.search(urllib.parse.quote(query))
            else:
                plugin.search(urllib.parse.quote(query), category)
        except BaseException as error:
            traceback.print_exc()
            emit("failed", id=name, message=f"{type(error).__name__}: {error}")

    with ThreadPoolExecutor(max_workers=8) as pool:
        list(pool.map(run, names))


def download(folder, name, url):
    plugin = load(folder, name)()
    if not hasattr(plugin, "download_torrent"):
        emit("file", path=download_file(url).split(" ", 1)[0])
        return
    capture = io.StringIO()
    previous, sys.stdout = sys.stdout, capture  # plugins print "path url"
    try:
        plugin.download_torrent(url)
    finally:
        sys.stdout = previous
    line = capture.getvalue().strip().splitlines()[-1]
    if line.startswith("magnet:"):
        emit("magnet", link=line.split(" ", 1)[0])
    else:
        emit("file", path=line.rsplit(" ", 1)[0])


def main():
    command, folder, *rest = sys.argv[1:]
    sys.path.insert(0, os.path.dirname(folder))
    package = types.ModuleType("engines")
    package.__path__ = [folder]
    sys.modules["engines"] = package
    _install_modules()
    if command == "list":
        describe(folder)
    elif command == "search":
        search(folder, [n for n in rest[0].split(",") if n], rest[1], rest[2])
    elif command == "download":
        download(folder, rest[0], rest[1])


main()
