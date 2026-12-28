"""Check staged content or the reachable history. Report locations, never matched text."""
import argparse
import json
import os
import re
import struct
import subprocess
import sys

RULES = {
    "local path": r"(?<![a-z])(?:[a-z]:[\\/]+[\w.]|/(?:home|users|mnt|media)/|\\\\[\w.-]+\\[\w$.-]+\\)",
    "email": r"[\w.+-]+@[\w-]+(?:\.[\w-]+)+",
    "windows identity": r"\bS-1-5-21-(?:\d+-){3}\d+\b",
    "private key": r"-----BEGIN (?:[\w ]+ )?PRIVATE KEY-----",
    "credential": r"\b(?:gh[pousr]_[\w]{24,}|github_pat_[\w]{20,}|AKIA[A-Z0-9]{16}|"
                  r"AIza[\w-]{30,}|sk-[\w-]{24,}|xox[baprs]-[\w-]{18,}|eyJ[\w-]{12,}\.[\w-]{12,}\.[\w-]+)",
    "embedded credentials": r"://[^\s/:]+:[^\s/]+@",
    "secret assignment": r"""\b(?:password|passwd|api[_-]?key|client[_-]?secret|access[_-]?token|"""
                         r"""refresh[_-]?token|token|secret|cookie|authorization)['"]?\s*[:=]\s*['"]"""
                         r"""(?:bearer\s+)?[\w.+/=-]{8,}""",
    "plain credential": r"\b(?:password|passwd|api[_-]?key|client[_-]?secret|access[_-]?token|"
                        r"refresh[_-]?token|token|secret|cookie)\s*[:=]\s*[\w+/=-]{12,}(?![\w.(])",
    "authorization": r"\b(?:authorization:\s*(?:basic|bearer)|bearer)\s+[a-z0-9._+/=-]{16,}",
    "private IP": r"(?<![\d.])(?:192\.168|10\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01]))(?:\.\d{1,3}){2}(?![\d.])",
}
PATTERNS = [(name, re.compile(regex, re.I)) for name, regex in RULES.items()]
PRIVATE_FILE = re.compile(
    r"(?:^|/)(?:\.work|artifacts|bin|obj|before-msi-[^/]+)(?:/|$)|"
    r"(?:^|/)(?:\.env(?:\..*)?|settings\.json.*|proxy\.dat.*|events\.jsonl.*|cookies.*\.txt|id_rsa|id_ed25519)$|"
    r"\.(?:db(?:-wal|-shm|-journal)?|sqlite3?|pfx|p12|pem|key|log|info\.json|msi|pdb|exe|user|suo)$", re.I)


def git(*args):
    return subprocess.check_output(["git", *args])


def github_test_merge():
    """Identify only the temporary merge of the two exact commits from the PR event."""
    env = os.environ
    if env.get("GITHUB_ACTIONS") != "true" or env.get("GITHUB_EVENT_NAME") != "pull_request":
        return None
    with open(env["GITHUB_EVENT_PATH"], encoding="utf-8") as stream:
        event = json.load(stream)
    if env.get("GITHUB_REF") != f"refs/pull/{event['number']}/merge":
        return None
    pr = event["pull_request"]
    expected = [env["GITHUB_SHA"], pr["base"]["sha"], pr["head"]["sha"]]
    if git("rev-list", "--parents", "-1", "HEAD").decode().split() == expected:
        return expected[0].encode("ascii")
    return None


def findings(text):
    for name, pattern in PATTERNS:
        match = pattern.search(text)
        if match:
            yield name, text.count("\n", 0, match.start()) + 1


def decode(data):
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        # Compressed pixels are not text. Check the other chunks, including provenance.
        index, chunks = 8, []
        while index < len(data):
            size, kind = struct.unpack_from(">I4s", data, index)
            body = data[index + 8:index + 8 + size]
            if kind in (b"eXIf", b"iTXt", b"tEXt", b"zTXt"):
                raise SystemExit("Review or strip PNG text and EXIF metadata")
            if kind == b"caBX":
                # Public certificate authority contact in the mascot's provenance record.
                body = body.replace(b"ca@" + b"trufo.ai", b"")
            if kind != b"IDAT":
                chunks.append(body)
            index += size + 12
            if kind == b"IEND":
                break
        if index != len(data):
            raise SystemExit("Invalid PNG or unexpected trailing data")
        data = b"\n".join(chunks)
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        return data.decode("utf-16")
    if b"\x00" in data:
        # Also inspect printable strings in images and other binary resources.
        return "\n".join(s.decode("ascii") for s in re.findall(rb"[ -~]{6,}", data))
    return data.decode("utf-8-sig", "replace")


def entries(history):
    revisions = git("rev-list", "HEAD").splitlines() if history else [None]
    for rev in revisions:
        if rev:
            label = rev[:10].decode()
            yield label, "message", None, git("show", "-s", "--format=%B", rev)
            rows = git("ls-tree", "-r", "-z", rev)
        else:
            label = "index"
            rows = git("ls-files", "-s", "-z")
        for record in rows.split(b"\0"):
            if not record:
                continue
            meta, name = record.split(b"\t", 1)
            oid = meta.split()[2 if rev else 1]
            yield label, name.decode("utf-8", "replace"), oid, None


def check(history):
    if history and git("rev-parse", "--is-shallow-repository").strip() == b"true":
        raise SystemExit("Full history required. Fetch with depth 0.")
    failures, seen = set(), set()
    if history:
        # Inspect the owner's time zone without displaying personal Git metadata.
        merge = github_test_merge()
        rows = git("log", "--reverse", "--format=%H%x00%an%x00%ai%x00%cn%x00%ci", "HEAD").splitlines()
        owner = rows[0].split(b"\0")[1].lower()
        for row in rows:
            sha, author, authored, committer, committed = row.split(b"\0")
            for name, date in ((author, authored), (committer, committed)):
                if name.lower() == owner and not date.endswith(b"+0000"):
                    if sha == merge and committer == b"GitHub":
                        print("::warning::GitHub generated a temporary PR merge with a non-UTC timestamp. "
                              "Both branch histories remain subject to the UTC check.")
                    else:
                        failures.add(f"{sha[:10].decode()} non-UTC project owner timestamp")
    for label, path, oid, message in entries(history):
        blocked = PRIVATE_FILE.search(path) or next(findings(path), None)
        if blocked:
            failures.add(f"{label} {oid[:10].decode()} restricted filename")
            continue
        if oid:
            if oid in seen:
                continue
            seen.add(oid)
            message = git("cat-file", "blob", oid)
        location = path if re.fullmatch(r"[\w./-]+", path) else "(file)"
        for kind, line in findings(decode(message)):
            failures.add(f"{label} {location}:{line} {kind}")
    for failure in sorted(failures):
        print(failure, file=sys.stderr)
    print(f"Checked {len(seen)} unique files. Findings: {len(failures)}")
    return int(bool(failures))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--history", action="store_true", help="HEAD and all its ancestors")
    mode.add_argument("--staged", action="store_true", help="full Git index")
    args = parser.parse_args()
    sys.exit(check(args.history))
