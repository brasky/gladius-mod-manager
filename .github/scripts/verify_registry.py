#!/usr/bin/env python3
"""Verify a Gladius Mod Manager registry checkout: mods/<id>.json files and the generated index.json.

Mirrors the rules in gmm (src/Gladius.Build/RegistryFiles.cs and ModRegistry.cs) so the registry can be
checked without building the manager. Standard library only; Python 3.11+ (for tomllib).

    verify_registry.py [--root DIR] [--download ID ...] [--download-all] [--require-index | --write-index]

Structure checks always cover every mod file. Downloads (fetch each listed file at its pinned commit and
compare SHA-256) cover the mods named with --download, or all of them with --download-all. Authors change
only mod files; --write-index regenerates index.json from them (the workflow does this on main), and
--require-index fails if index.json lists anything else.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
import re
import sys
import tomllib
import urllib.error
import urllib.request
from pathlib import Path

SCHEMA = 2
REPO = re.compile(r"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,38}/[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,99}\Z")
MOD_ID = re.compile(r"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,79}\Z")
COMMIT = re.compile(r"\A[0-9a-fA-F]{40}\Z")
SHA256 = re.compile(r"\A[0-9a-fA-F]{64}\Z")
PART = re.compile(r"\A[a-zA-Z0-9_-][a-zA-Z0-9._ -]*\Z")
RESERVED = re.compile(r"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|\Z)", re.IGNORECASE)
SEMVER = re.compile(
    r"\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)"
    r"(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?"
    r"(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?\Z")
FIELDS = ["id", "name", "version", "description", "repository", "commit", "folder", "files", "category", "changelog"]
MiB = 1 << 20


class Problem(Exception):
    pass


def precedence(version):
    """SemVer 2.0 precedence key: build metadata ignored, a release outranks its pre-releases."""
    m = SEMVER.match(version)
    if not m:
        raise Problem(f"'{version}' is not a SemVer version such as 1.2.0")
    core = tuple(int(m.group(i)) for i in (1, 2, 3))
    if m.group(4) is None:
        return core + ((1,),)
    ids = tuple((0, int(p), "") if p.isdigit() else (1, 0, p) for p in m.group(4).split("."))
    return core + ((0,) + ids,)


def text(value, limit):
    return isinstance(value, str) and value.strip() != "" and len(value) <= limit and not any(
        ord(c) < 32 or ord(c) == 127 for c in value)


def safe_path(path):
    return len(path) <= 240 and all(
        PART.match(p) and not p.endswith((".", " ")) and not RESERVED.match(p) for p in path.split("/"))


def check_release(r, where):
    if not isinstance(r, dict):
        raise Problem(f"{where}: each version must be an object")
    unknown = set(r) - set(FIELDS)
    if unknown:
        raise Problem(f"{where}: unknown fields {sorted(unknown)}")
    ok = (REPO.match(r.get("repository") or "") and COMMIT.match(r.get("commit") or "")
          and MOD_ID.match(r.get("id") or "") and text(r.get("name"), 150) and text(r.get("version"), 64)
          and isinstance(r.get("description"), str) and len(r["description"]) <= 3000
          and isinstance(r.get("folder"), str) and (r["folder"] == "" or safe_path(r["folder"]))
          and isinstance(r.get("files"), dict) and 0 < len(r["files"]) and "mod.toml" in r["files"])
    if not ok:
        raise Problem(f"{where}: invalid listing; check the metadata, commit and file list")
    if "category" in r and not text(r["category"], 36):
        raise Problem(f"{where}: invalid category")
    if "changelog" in r and not (isinstance(r["changelog"], str) and len(r["changelog"]) <= 4000):
        raise Problem(f"{where}: invalid changelog")
    seen = set()
    for path, digest in r["files"].items():
        allowed = (path in ("mod.toml", "thumbnail.png") or path.startswith("files/")
                   or (path.startswith("patches/") and path.count("/") == 1 and path.endswith(".toml")))
        if not (safe_path(path) and allowed and path.lower() not in seen and SHA256.match(digest or "")):
            raise Problem(f"{where}: invalid file entry {path!r}")
        seen.add(path.lower())


def load_mod(path):
    expected = path.stem
    try:
        data = json.loads(path.read_bytes())
    except json.JSONDecodeError as e:
        raise Problem(f"{path.name}: invalid JSON: {e}")
    if not isinstance(data, dict) or data.get("schema") != SCHEMA:
        raise Problem(f"{path.name}: expected schema {SCHEMA}")
    if set(data) - {"schema", "id", "repository", "versions", "withdrawn"}:
        raise Problem(f"{path.name}: unknown fields {sorted(set(data) - {'schema', 'id', 'repository', 'versions', 'withdrawn'})}")
    if data.get("id") != expected:
        raise Problem(f"{path.name}: lists {data.get('id')!r}; the file name must match the mod ID")
    if not REPO.match(data.get("repository") or ""):
        raise Problem(f"{path.name}: invalid repository")
    versions = data.get("versions")
    if not isinstance(versions, list) or not versions:
        raise Problem(f"{path.name}: expected at least one version")
    previous = None
    seen = set()
    for r in versions:
        check_release(r, f"{path.name} {r.get('version') if isinstance(r, dict) else '?'}")
        if r["id"] != data["id"] or r["repository"].lower() != data["repository"].lower():
            raise Problem(f"{path.name} {r['version']}: every version must have the file's ID and repository")
        key = precedence(r["version"])
        if r["version"] in seen:
            raise Problem(f"{path.name}: version {r['version']} is listed twice")
        if previous is not None and key >= previous[0]:
            raise Problem(f"{path.name}: versions must be listed newest first ({r['version']} after {previous[1]})")
        seen.add(r["version"])
        previous = (key, r["version"])
    withdrawn = data.get("withdrawn", [])
    if not isinstance(withdrawn, list) or any(v not in seen for v in withdrawn):
        raise Problem(f"{path.name}: every withdrawn version must be listed")
    return data


def listed(mod):
    return [v for v in mod["versions"] if v["version"] not in mod.get("withdrawn", [])]


def prerelease(version):
    return SEMVER.match(version).group(4) is not None


def expected_index(mods):
    """Each mod's newest offered version, plus its newest stable one when the newest is a pre-release."""
    entries = []
    for name in sorted(mods):
        offered = listed(mods[name])
        if not offered:
            continue
        entries.append(offered[0])
        if prerelease(offered[0]["version"]):
            stable = next((v for v in offered if not prerelease(v["version"])), None)
            if stable:
                entries.append(stable)
    return {"schema": SCHEMA, "mods": entries}


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


OPENER = urllib.request.build_opener(NoRedirect)


def fetch(repo, commit, path, keep=False):
    """Streams one file with no size limit. Returns its SHA-256, its size and, with keep, its bytes."""
    url = f"https://raw.githubusercontent.com/{repo}/{commit}/{path}"
    digest, kept, size = hashlib.sha256(), bytearray(), 0
    try:
        with OPENER.open(url, timeout=120) as response:
            while chunk := response.read(MiB):
                digest.update(chunk)
                size += len(chunk)
                if keep:
                    kept += chunk
    except urllib.error.HTTPError as e:
        raise Problem(f"{url}: GitHub returned {e.code}")
    return digest.hexdigest(), size, bytes(kept)


def size_text(size):
    if size < 1024:
        return f"{size:,} bytes"
    for unit in ("KiB", "MiB", "GiB", "TiB"):
        size /= 1024
        if size < 1024 or unit == "TiB":
            return f"{size:,.1f} {unit}"


def download(r):
    """Downloads and checks one version. Returns its file count and total size in bytes."""
    where = f"{r['id']} {r['version']}"

    def get(name):
        relative = name if r["folder"] == "" else f"{r['folder']}/{name}"
        # Keep the TOML files, which are checked below; replacements are only hashed.
        return fetch(r["repository"], r["commit"], relative, keep=name == "mod.toml" or name.startswith("patches/"))

    names = sorted(r["files"])
    # One download per CPU core at a time; results come back in name order.
    with ThreadPoolExecutor(max_workers=os.cpu_count() or 1) as pool:
        fetched = list(pool.map(get, names))
    for name, (actual, _, data) in zip(names, fetched):
        digest = r["files"][name]
        if actual.upper() != digest.upper():
            raise Problem(f"{where}: {name} does not match its SHA-256 at {r['commit']}")
        if name == "mod.toml":
            try:
                manifest = tomllib.loads(data.decode("utf-8"))
            except (UnicodeDecodeError, tomllib.TOMLDecodeError) as e:
                raise Problem(f"{where}: mod.toml is not valid TOML: {e}")
            for key in ("id", "name", "version"):
                if manifest.get(key) != r[key]:
                    raise Problem(f"{where}: mod.toml {key} is {manifest.get(key)!r}, listing says {r[key]!r}")
            if str(manifest.get("game", "4C410008")).upper() != "4C410008":
                raise Problem(f"{where}: mod.toml targets another game")
        elif name.startswith("patches/"):
            try:
                patch = tomllib.loads(data.decode("utf-8"))
            except (UnicodeDecodeError, tomllib.TOMLDecodeError) as e:
                raise Problem(f"{where}: {name} is not valid TOML: {e}")
            if "xbe_patch" in patch or "emu_patch" in patch:
                raise Problem(f"{where}: {name} has native patches, which registry installs don't support")
    total = sum(size for _, size, _ in fetched)
    print(f"Verified {where} from {r['repository']}@{r['commit']}: {len(names):,} files, {size_text(total)}")
    return len(names), total


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", default=".", type=Path)
    parser.add_argument("--download", nargs="*", default=[], metavar="ID")
    parser.add_argument("--download-all", action="store_true")
    index_mode = parser.add_mutually_exclusive_group()
    index_mode.add_argument("--require-index", action="store_true")
    index_mode.add_argument("--write-index", action="store_true")
    args = parser.parse_args()

    problems = []
    mods = {}
    folder = args.root / "mods"
    for path in sorted(folder.glob("*.json")) if folder.is_dir() else []:
        try:
            mods[path.stem] = load_mod(path)
        except Problem as e:
            problems.append(str(e))
    lowered = {}
    for name in mods:
        if name.lower() in lowered:
            problems.append(f"mod IDs differ only by case: {lowered[name.lower()]}, {name}")
        lowered[name.lower()] = name

    index_path = args.root / "index.json"
    if args.require_index and not problems:
        try:
            actual = json.loads(index_path.read_bytes()) if index_path.is_file() else None
        except json.JSONDecodeError as e:
            actual = None
            problems.append(f"index.json: invalid JSON: {e}")
        if actual != expected_index(mods):
            problems.append("index.json does not match the mod files; run gmm registry index")

    report = []
    targets = sorted(mods) if args.download_all else sorted(set(args.download))
    for name in targets:
        if name not in mods:
            if not (folder / f"{name}.json").exists():
                print(f"{name}: mod file removed; nothing to download")
            continue
        for r in listed(mods[name]):
            row = [r["id"], r["version"], f"`{r['repository']}@{r['commit'][:8]}`"]
            try:
                files, total = download(r)
                report.append(row + [f"{files:,}", size_text(total), "Verified"])
            except Problem as e:
                problems.append(str(e))
                report.append(row + ["", "", "Failed"])

    write_summary(report)
    for problem in problems:
        print(f"::error::{problem}" if os.environ.get("GITHUB_ACTIONS") else problem)
    if problems:
        return 1
    if args.write_index:
        index_path.write_text(json.dumps(expected_index(mods), indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
        print(f"Wrote index.json ({len(expected_index(mods)['mods'])} mods).")
    print(f"Registry OK: {len(mods)} mods, {sum(len(m['versions']) for m in mods.values())} versions.")
    return 0


def write_summary(report):
    """Adds the download table to the GitHub Actions job summary."""
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if not path:
        return
    lines = ["## Registry downloads", ""]
    if report:
        lines += ["| Mod | Version | Source | Files | Download size | Result |", "|---|---|---|--:|--:|---|"]
        lines += ["| " + " | ".join(row) + " |" for row in report]
    else:
        lines.append("No mod versions were downloaded.")
    with open(path, "a", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n\n")


if __name__ == "__main__":
    sys.exit(main())
