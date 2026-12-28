"""Verify the MSI payload and the .NET single-file app before staging a release."""
from collections import defaultdict
from pathlib import Path
import hashlib
import os
import re
import struct
import sys
import xml.etree.ElementTree as ET
import zlib

from privacy import findings


def require(condition, reason):
    if not condition:
        raise SystemExit(reason)


def inspect(label, content):
    # Windows PE resources contain both byte strings and UTF-16LE strings.
    if label == "yt-dlp-ui-manager.dll":
        content = content.replace(Path("src/Mascot.png").read_bytes(), b"")
    strings = re.findall(rb"[ -~]{6,}", content)
    strings.extend(s[::2] for s in re.findall(rb"(?:[ -~]\x00){6,}", content))
    text = "\n".join(s.decode("ascii") for s in strings)
    if label == "apphost":
        # Microsoft runtime build paths and diagnostic pipe names in the supplied host.
        text = re.sub(r"(?i)\b[a-z]:\\a\\_work\\\d+\\s\\src\\runtime\\", "", text)
        text = text.replace("\\\\.\\pipe\\", "")
    if label.endswith((".dll", ".deps.json")):
        # Assembly versions in .NET 10 look like private IPv4 addresses.
        text = re.sub(r'(?i)version(?:=|":\s*")10\.\d+\.\d+\.\d+', "", text)
        text = re.sub(r"(?m)^10\.0\.\d+\.0$", "", text)
    kinds = {kind for kind, _ in findings(text)}
    if kinds:
        raise SystemExit(f"{label}: review {', '.join(sorted(kinds))}")


def unpack_bundle(raw):
    # .NET bundle format 6. The apphost marker follows an offset to the manifest.
    marker = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
    header = struct.unpack_from("<Q", raw, raw.index(marker) - 8)[0]
    major, minor, count = struct.unpack_from("<III", raw, header)
    require((major, minor) == (6, 0) and 1 < count < 2000, "Review .NET bundle format")
    offset = header + 12

    def read_name():
        nonlocal offset
        length = 0
        for shift in range(0, 35, 7):
            byte = raw[offset]
            offset += 1
            length |= (byte & 127) << shift
            if byte < 128:
                break
        name = raw[offset:offset + length].decode()
        offset += length
        return name

    read_name()
    offset += 40
    first = header
    seen = set()
    for _ in range(count):
        start, size, compressed, _kind = struct.unpack_from("<QQQB", raw, offset)
        offset += 25
        name = read_name()
        require(name not in seen and ".." not in name, "Unexpected bundle name")
        seen.add(name)
        first = min(first, start)
        end = start + (compressed or size)
        require(end <= header, "Invalid bundle offset")
        payload = raw[start:end]
        if compressed:
            payload = zlib.decompress(payload, -15)
        require(len(payload) == size, "Invalid payload size")
        yield name, payload
    require(offset == len(raw), "Unexpected trailing bytes")
    inspect("apphost", raw[:first])


def check_bundle(raw):
    nuget = Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget/packages")
    packages = defaultdict(list)
    for path in nuget.rglob("*.dll"):
        packages[path.name.lower(), path.stat().st_size].append(path)
    expected = {"yt-dlp-ui-manager.dll", "yt-dlp-ui-manager.deps.json",
                "yt-dlp-ui-manager.runtimeconfig.json"}
    dependencies = 0
    for name, payload in unpack_bundle(raw):
        if name in expected:
            expected.remove(name)
            inspect(name, payload)
        else:
            candidates = packages[Path(name).name.lower(), len(payload)]
            require(any(path.read_bytes() == payload for path in candidates),
                    "Unexpected bundle entry or dependency differs from restored NuGet packages")
            dependencies += 1
    require(not expected, "Missing application payload")
    print(f"Checked application and {dependencies} exact NuGet dependency matches")


def check_package(directory, stage, version):
    exe = directory / "win-x64/yt-dlp-ui-manager.exe"
    msi = directory / f"yt-dlp-ui-manager-{version}-x64.msi"
    extracted = stage / "unpack"
    raw = exe.read_bytes()
    require((extracted / "File/Exe").read_bytes() == raw, "MSI and portable builds differ")
    require((extracted / "Icon/Manager.ico").read_bytes() == Path("src/App.ico").read_bytes(),
            "Unexpected MSI icon")
    xml = (stage / "inspected.wxs").read_text(encoding="utf-8-sig")
    manifest = ET.fromstring(xml)
    require([e.get("Name") for e in manifest.iter() if e.tag.endswith("}File")] == [exe.name],
            "Unexpected MSI file list")
    require(not any(e.tag.endswith("}CustomAction") for e in manifest.iter()), "Review custom actions")
    require(manifest.find("{*}Package").get("Version") == version, "Incorrect MSI version")
    require(not list(findings(xml.replace(str(extracted), "unpack"))), "Review MSI strings")
    for item in extracted.rglob("*"):
        if item.is_file() and item.name != "Exe":
            inspect("MSI resource", item.read_bytes())
    check_bundle(raw)
    publish = stage / "release"
    publish.mkdir()
    with (publish / "SHA256SUMS.txt").open("w", encoding="ascii", newline="\n") as sums:
        for path in (msi, exe):
            data = path.read_bytes()
            (publish / path.name).write_bytes(data)
            sums.write(f"{hashlib.sha256(data).hexdigest()}  {path.name}\n")
    print("MSI payload verified. Staged MSI, EXE and SHA256SUMS.txt.")


if __name__ == "__main__":
    check_package(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3])
