#!/usr/bin/env python3
"""Polite format inventory of support.d-link.ru/pub/Router.

Walks the model folders, keeps the ``Firmware/`` listings and classifies each
file by fetching only the first 64 KiB with a ``Range`` request (plus a larger
window for LZMA containers, to locate a trailing SquashFS).

One request per second, no parallelism. Results go to JSON; a summary is printed.

Usage:
    python dlink_survey.py --out dlink_scan.json
    python dlink_survey.py --limit 20 --delay 2
"""

import argparse
import json
import re
import ssl
import sys
import time
import urllib.parse
import urllib.request
from collections import Counter

DEFAULT_ROOT = "https://support.d-link.ru/pub/Router/"
UA = "Mozilla/5.0 (compatible; NyaImageTool format survey; one request per second)"
EXTENSIONS = (".bin", ".img", ".trx", ".chk", ".fw", ".pkg", ".tar.gz", ".zip")


def magic_name(data):
    if data[:4] == b"cr6b":
        return "cr6b"
    if data[:4] == b"wrgn":
        return "wrgn"
    if data[:4] == b"wrgg":
        return "wrgg"
    if data[:4] == b"BDCO":
        return "bdco"
    if data[:4] == b"DLK6":
        return "dlk6"
    if data[:4] == b"\xfa\x32\x00\x80":
        return "fa32"
    if data[:5] == b"\x5d\x00\x00\x80\x00":
        return "lzma"
    if data[:4] == b"\x27\x05\x19\x56":
        return "uimage"
    if data[:2] == b"\x1f\x8b":
        return "gzip"
    if data[:4] == b"PK\x03\x04":
        return "zip"
    if data[:4] == b"Rar!":
        return "rar"
    if data[:6] == b"7z\xbc\xaf\x27\x1c":
        return "7z"
    if data[:4] == b"HDR0":
        return "hdr0"
    if data[:4] == b"SHRS":
        return "shrs"
    if data[:4] == b"\x5e\xa3\xa4\x17":
        return "seama"
    if data[:7] == b"DIR600M":
        return "dir600m"
    if data[:8] == b"IMGDATA!":
        return "imgdata"
    if data[:4] == b"AVB0":
        return "avb"
    if data[:4] == b"CrAU":
        return "payload"
    if data[:8] == b"ANDROID!":
        return "android"
    if data[:4] in (b"hsqs", b"sqsh"):
        return "squashfs"
    if data[:3] == b"BZh":
        return "bzip2"
    if data[:6] == b"\xfd7zXZ\x00":
        return "xz"
    if data[:3] == b"MMM":
        return "mtk-gfh"
    if data[:4] == b"BOOT":
        return "boot"
    if data[:2] == b"\x60\xea":
        return "arj"
    if data[:8] == b"D-Link_W":
        return "dlink-w"
    if data[:8] == b"D-Link_D":
        return "dlink-d"
    if data[:8] == b"D-Link_T":
        return "dlink-t"
    if len(data) >= 262 and data[257:262] == b"ustar":
        return "tar"
    return "unknown"


class Client:
    def __init__(self, delay, verbose):
        self.delay = delay
        self.verbose = verbose
        self.ctx = ssl._create_unverified_context()

    def fetch(self, url, extra=None):
        time.sleep(self.delay)
        headers = {"User-Agent": UA}
        if extra:
            headers.update(extra)
        request = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(request, context=self.ctx, timeout=45) as response:
            return response.status, dict(response.headers), response.read()

    def head_of(self, url, count=0x10000):
        status, headers, data = self.fetch(url, {"Range": "bytes=0-%d" % (count - 1)})
        size = None
        match = re.search(r"/(\d+)$", headers.get("Content-Range", ""))
        if match:
            size = int(match.group(1))
        return headers, data, size


def hrefs(html):
    return [urllib.parse.unquote(x) for x in re.findall(r'href="([^"?][^"]*)"', html)]


def model_dirs(html, root):
    names = set()
    for href in hrefs(html):
        if href.endswith("/") and not href.startswith("http") and href != "../":
            names.add(href.rstrip("/"))
    return sorted(names)


def firmware_files(client, root, model, log):
    model_url = urllib.parse.urljoin(root, urllib.parse.quote(model) + "/")
    _, _, page = client.fetch(model_url)
    links = hrefs(page.decode("utf-8", "replace"))
    folders = [x for x in links if x.rstrip("/").lower().endswith("firmware")]
    if not folders:
        return []
    fw_url = urllib.parse.urljoin(model_url, folders[0].rstrip("/") + "/")
    _, _, page = client.fetch(fw_url)
    files = []
    for href in hrefs(page.decode("utf-8", "replace")):
        low = href.lower()
        if any(low.endswith(ext) for ext in EXTENSIONS):
            files.append(urllib.parse.urljoin(fw_url, href))
    return files


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", default=DEFAULT_ROOT)
    parser.add_argument("--out", default="dlink_scan.json")
    parser.add_argument("--delay", type=float, default=1.0)
    parser.add_argument("--limit", type=int, default=0, help="only the first N models")
    parser.add_argument("--quiet", action="store_true")
    args = parser.parse_args()

    sys.stdout.reconfigure(errors="replace")
    client = Client(args.delay, not args.quiet)

    def log(*parts):
        line = " ".join(str(x) for x in parts)
        print(line, flush=True)

    _, _, page = client.fetch(args.root)
    models = model_dirs(page.decode("utf-8", "replace"), args.root)
    if args.limit:
        models = models[: args.limit]
    log("models", len(models))

    files = []
    for model in models:
        try:
            files.extend((model, url) for url in firmware_files(client, args.root, model, log))
        except Exception as error:  # noqa: BLE001 - survey tool, keep going
            log("model error", model, error)
    log("files", len(files))

    results = []
    lzma_budget = 30
    for index, (model, url) in enumerate(files):
        try:
            headers, head, size = client.head_of(url)
            kind = magic_name(head)
            record = {
                "model": model,
                "file": urllib.parse.unquote(url.rsplit("/", 1)[-1]),
                "url": url,
                "size": size,
                "magic": kind,
                "head": head[:8].hex(),
            }
            if kind == "lzma" and size and size > 0x400000 and lzma_budget > 0:
                lzma_budget -= 1
                _, tail, _ = client.head_of(url, 0x400000)
                # range starts at 0, so a match here is an absolute offset
                position = tail.find(b"hsqs")
                record["rootfs_offset"] = position if position >= 0 else None
            results.append(record)
            log("file", model, record["file"], kind, size)
        except Exception as error:  # noqa: BLE001
            log("file error", model, url, error)
        if (index + 1) % 10 == 0:
            write(args.out, results)
    write(args.out, results)

    log("summary", Counter(r["magic"] for r in results))
    for record in results:
        if record["magic"] in ("bdco", "dlk6", "arj", "dlink-w", "dlink-d", "dlink-t",
                               "fa32", "wrgn", "lzma", "shrs"):
            log("HIT", record["model"], record["file"], record["magic"], record["size"],
                record.get("rootfs_offset", ""))


def write(path, results):
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(results, handle, ensure_ascii=False, indent=1)


if __name__ == "__main__":
    main()
