#!/usr/bin/env python3
"""The release workflow's guards, and the one code path that creates a release.

`.github/workflows/release.yml` calls each subcommand as one step, so a step
that fails names the check that stopped the release. Every check but two is
here rather than inline in the workflow: the binary's `--version` stamp, which
runs the built binary, and `sha256sum --check` on the downloaded artifact, both
pinned by `ReleasePipelineTests`. The rest are here so that
`ReleaseScriptTests` can run them against planted inputs: a moved tag, a dirty tree, a missing toolchain, a
symbol file beside a binary, a token inside one, and a release missing an
asset.

It uses the standard library only, so it runs on the runner's own python3 with
nothing installed, and talks to the GitHub REST API with the job's
GITHUB_TOKEN, which is the only credential the release has. The API base comes
from GITHUB_API_URL. The tests point it at a file:// directory of canned
answers for the read-only checks, and at a loopback fake of the releases API
for `publish`.

Subcommands:

  tag TAG                     validate a vMAJOR.MINOR.PATCH tag, print version=
  toolchain                   clang on PATH, and the zlib headers it can include
  source --tag T --commit C   HEAD is C, the tree is clean, the tag is still at C
  inspect DIR --expect NAME   only the named binaries, no source, symbols,
                              configuration, or agent token
  publish ...                 find or create the tag's release, attach assets
  readback ...                every expected asset is on the release, whole
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

TAG = re.compile(r"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)")
COMMIT = re.compile(r"[0-9a-f]{40}")

# An issued agent key is the marker, 11 base64url characters, a full stop, and
# 43 more (AgentKeyShape.cs). The marker alone is in every binary, because the
# key-shape check compares against it, so what is refused is the marker
# followed by a key's prefix and its separator, in UTF-8 and in UTF-16LE, the
# encoding .NET keeps string literals in.
TOKEN_ASCII = re.compile(rb"vlt_agent_[A-Za-z0-9_-]{11}\.")
TOKEN_UTF16 = re.compile(
    b"".join(re.escape(bytes([c, 0])) for c in b"vlt_agent_")
    + rb"(?:[A-Za-z0-9_-]\x00){11}\.\x00"
)

SOURCE_SUFFIXES = (".cs", ".cshtml", ".razor", ".csproj", ".props", ".targets")
SYMBOL_SUFFIXES = (".pdb", ".dbg", ".debug", ".mdb", ".dwarf")
CONFIG_SUFFIXES = (".json", ".config", ".xml", ".ini", ".yaml", ".yml", ".env", ".toml")

USER_AGENT = "vault-cli-release"


class Refused(Exception):
    """A check that failed; the message is the one line the step prints."""


def fail(message: str) -> None:
    raise Refused(message)


# ---------------------------------------------------------------- the API


def api_base() -> str:
    base = os.environ.get("GITHUB_API_URL", "").rstrip("/")
    repository = os.environ.get("GITHUB_REPOSITORY", "")
    if not base or not repository:
        fail("GITHUB_API_URL and GITHUB_REPOSITORY must both be set")
    return f"{base}/repos/{repository}"


def request(
    url: str,
    *,
    method: str = "GET",
    accept: str = "application/vnd.github+json",
    body: bytes | None = None,
    content_type: str | None = None,
) -> tuple[int, bytes]:
    headers = {"Accept": accept, "User-Agent": USER_AGENT, "X-GitHub-Api-Version": "2022-11-28"}
    token = os.environ.get("GITHUB_TOKEN")
    if token and url.startswith("https://"):
        headers["Authorization"] = f"Bearer {token}"
    if content_type:
        headers["Content-Type"] = content_type
    req = urllib.request.Request(url, data=body, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=120) as response:
            return getattr(response, "status", 200) or 200, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()
    except urllib.error.URLError as error:
        if url.startswith("file:"):
            # A canned answer that is not there stands for a 404.
            return 404, b""
        fail(f"{method} {url} failed: {error.reason}")
    raise AssertionError("unreachable")


def get_json(url: str) -> object | None:
    status, payload = request(url)
    if status == 404:
        return None
    if status != 200:
        fail(f"GET {url} answered {status}: {payload[:200]!r}")
    return json.loads(payload)


# ---------------------------------------------------------------- tag


def command_tag(args: argparse.Namespace) -> None:
    match = TAG.fullmatch(args.tag or "")
    if not match:
        fail(f"'{args.tag}' is not a release tag; a release tag is vMAJOR.MINOR.PATCH")
    print(f"name={args.tag}")
    print(f"version={args.tag[1:]}")


# ---------------------------------------------------------------- toolchain


def command_toolchain(_: argparse.Namespace) -> None:
    """Native AOT on linux-x64 links with clang against zlib. Both are checked
    before anything builds, and a missing one fails with its name and the
    package that provides it, because there is no automatic fallback."""
    clang = shutil.which("clang")
    if clang is None:
        fail("the native AOT toolchain is missing: clang is not on PATH (install the clang package)")
    probe = subprocess.run(
        [clang, "-E", "-x", "c", "-"],
        input=b"#include <zlib.h>\n",
        capture_output=True,
        check=False,
    )
    if probe.returncode != 0:
        fail(
            "the native AOT toolchain is missing: clang cannot include zlib.h, so the zlib"
            " development headers are absent (install zlib1g-dev)"
        )
    version = subprocess.run([clang, "--version"], capture_output=True, text=True, check=False)
    first = (version.stdout or "").splitlines()[:1]
    print(f"clang: {clang} ({first[0] if first else 'version unknown'}); zlib.h: present")


# ---------------------------------------------------------------- source


def git(*arguments: str) -> str:
    # No global or system configuration, and no file system monitor or
    # untracked cache, can answer `git status` in place of the tree itself.
    # The repository's own .git/config still applies; on a shared runner that
    # is part of the exposure ADR 0015 records, not something a step can close.
    environment = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    command = ["git", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", *arguments]
    result = subprocess.run(command, capture_output=True, text=True, check=False, env=environment)
    if result.returncode != 0:
        fail(f"git {' '.join(arguments)} failed: {result.stderr.strip()}")
    return result.stdout


def tag_commit(tag: str) -> str:
    """The commit the tag names on GitHub now, asked of the API rather than of
    the checkout, which holds whatever the tag named when it was fetched."""
    url = f"{api_base()}/commits/{urllib.parse.quote(f'refs/tags/{tag}', safe='/')}"
    status, payload = request(url, accept="application/vnd.github.sha")
    if status == 404:
        fail(f"tag {tag} does not exist")
    if status != 200:
        fail(f"resolving tag {tag} answered {status}")
    commit = payload.decode("ascii", "replace").strip()
    if not COMMIT.fullmatch(commit):
        fail(f"resolving tag {tag} did not answer a commit")
    return commit


def command_source(args: argparse.Namespace) -> None:
    """What is about to be built, or packaged, is the tag's commit and nothing
    else: the checkout is at the commit resolved when the run started, the
    tree holds no change and no untracked file, and the tag still names that
    commit, so a tag force-moved mid-run fails the run instead of shipping
    the new commit's bytes."""
    if not TAG.fullmatch(args.tag or ""):
        fail(f"'{args.tag}' is not a release tag")
    if not COMMIT.fullmatch(args.commit or ""):
        fail(f"'{args.commit}' is not a full commit id")

    if args.pushed is not None and args.pushed != args.commit:
        fail(f"the tag push named {args.pushed} but the checkout of {args.tag} is at {args.commit}")

    head = git("rev-parse", "HEAD").strip()
    if head != args.commit:
        fail(f"the checkout is at {head}, not at {args.commit}, the commit {args.tag} named when the run started")

    status = ["status", "--porcelain=v1", "--untracked-files=all"]
    if args.pristine:
        status.append("--ignored")
    changes = git(*status).splitlines()
    if changes:
        listed = ", ".join(line[3:] for line in changes[:5])
        more = f" and {len(changes) - 5} more" if len(changes) > 5 else ""
        fail(f"the working tree does not match {args.commit}: {listed}{more}")

    now = tag_commit(args.tag)
    if now != args.commit:
        fail(f"tag {args.tag} has moved: it named {args.commit} when the run started and names {now} now")
    print(f"{args.tag} is {args.commit}, checked out with a clean tree")


# ---------------------------------------------------------------- inspect


def command_inspect(args: argparse.Namespace) -> None:
    """The directory holds exactly the expected binaries, each non-empty, no
    loose file in it is source, symbols, or configuration, and no file's bytes
    hold an agent token. A single-file bundle's embedded runtimeconfig and
    deps files are inside the binary and are not loose files. Every problem is
    listed before failing, so one run shows them all."""
    root = args.directory
    if not os.path.isdir(root):
        fail(f"{root} is not a directory")
    expected = set(args.expect)
    problems: list[str] = []
    seen: set[str] = set()
    for directory, _, files in os.walk(root):
        for name in sorted(files):
            path = os.path.join(directory, name)
            relative = os.path.relpath(path, root).replace(os.sep, "/")
            lower = name.lower()
            seen.add(relative)
            if lower.endswith(SOURCE_SUFFIXES):
                problems.append(f"{relative} is a source file")
            elif lower.endswith(SYMBOL_SUFFIXES):
                problems.append(f"{relative} is a debug symbol file")
            elif lower.startswith("appsettings") or lower.endswith(CONFIG_SUFFIXES):
                problems.append(f"{relative} is a configuration file")
            elif relative not in expected:
                problems.append(f"{relative} is not an expected artifact")
            with open(path, "rb") as stream:
                content = stream.read()
            if TOKEN_ASCII.search(content) or TOKEN_UTF16.search(content):
                problems.append(f"{relative} contains an agent token (vlt_agent_...)")
            if relative in expected and not content:
                problems.append(f"{relative} is empty")
    for name in sorted(expected - seen):
        problems.append(f"{name} is missing")
    if problems:
        fail("the artifacts failed inspection: " + "; ".join(problems))
    print(f"{root}: {', '.join(sorted(seen))}, nothing else")


# ---------------------------------------------------------------- release


def sha256(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def version_of(tag: str) -> tuple[int, int, int] | None:
    match = TAG.fullmatch(tag or "")
    return (int(match[1]), int(match[2]), int(match[3])) if match else None


def make_latest(tag: str) -> str:
    """Whether publishing this tag's release makes it Latest, which is what a
    download that names no tag takes: only when no published release
    has a higher version, so a patch to an older line, or a late re-dispatch,
    never moves Latest backwards."""
    listed = get_json(f"{api_base()}/releases?per_page=100")
    published = [
        version_of(candidate.get("tag_name", ""))
        for candidate in (listed if isinstance(listed, list) else [])
        if not candidate.get("draft") and candidate.get("tag_name") != tag
    ]
    highest = max((version for version in published if version is not None), default=None)
    return "true" if highest is None or version_of(tag) > highest else "false"


def find_release(tag: str) -> dict | None:
    """The tag's release, published or draft. The by-tag endpoint returns only
    a published one, so a draft left by an interrupted run is found in the
    list instead."""
    base = api_base()
    release = get_json(f"{base}/releases/tags/{urllib.parse.quote(tag, safe='')}")
    if isinstance(release, dict):
        return release
    listed = get_json(f"{base}/releases?per_page=100")
    for candidate in listed if isinstance(listed, list) else []:
        if candidate.get("tag_name") == tag:
            return candidate
    return None


def create_release(tag: str, commit: str, notes: str) -> dict:
    """The one place a release is created. It starts as a draft, so nobody
    can download a release whose assets are still uploading, and it names the
    built commit, so GitHub can never create the tag from another one."""
    status, payload = request(
        f"{api_base()}/releases",
        method="POST",
        body=json.dumps(
            {"tag_name": tag, "target_commitish": commit, "name": tag, "body": notes, "draft": True}
        ).encode(),
        content_type="application/json",
    )
    if status != 201:
        fail(f"creating the release for {tag} answered {status}: {payload[:300]!r}")
    return json.loads(payload)


def asset_matches(asset: dict, path: str) -> bool | None:
    """Whether an asset already on the release is this file: by GitHub's
    digest where it reports one, else unknown."""
    digest = asset.get("digest")
    if isinstance(digest, str) and digest.startswith("sha256:"):
        return digest[len("sha256:"):] == sha256(path)
    return None


def command_publish(args: argparse.Namespace) -> None:
    """Find or create the tag's release, attach each asset, publish the draft,
    and read it back. An asset already on the release with the same bytes is
    kept. On a published release, one with different bytes, or with no digest
    to compare, fails the run: a reproducible build of one commit cannot
    produce two, and replacing it would change the release under whoever
    downloaded it. A draft has no downloaders, so a draft's stale asset, such
    as one an interrupted upload left, is replaced."""
    with open(args.notes, encoding="utf-8") as stream:
        notes = stream.read()
    require_commit(args.tag, args.commit)
    release = find_release(args.tag)
    if release is None:
        release = create_release(args.tag, args.commit, notes)
        print(f"created a draft release for {args.tag}")
    else:
        print(f"found the {'draft ' if release.get('draft') else ''}release for {args.tag}")

    existing = {asset["name"]: asset for asset in release.get("assets", [])}
    upload = release["upload_url"].split("{", 1)[0]
    for name in args.asset:
        path = os.path.join(args.directory, name)
        if name in existing:
            same = asset_matches(existing[name], path)
            if same is True:
                print(f"{name}: already attached with the same bytes")
                continue
            if not release.get("draft"):
                fail(f"{name} is already on the {args.tag} release with different or unverifiable bytes")
            delete_status, _ = request(existing[name]["url"], method="DELETE")
            if delete_status != 204:
                fail(f"removing the draft's stale {name} answered {delete_status}")
        with open(path, "rb") as stream:
            content = stream.read()
        status, payload = request(
            f"{upload}?name={urllib.parse.quote(name)}",
            method="POST",
            body=content,
            content_type="application/octet-stream",
        )
        if status != 201:
            fail(f"uploading {name} answered {status}: {payload[:300]!r}")
        print(f"{name}: attached, {len(content)} bytes")

    if release.get("draft"):
        status, payload = request(
            release["url"],
            method="PATCH",
            body=json.dumps(
                {
                    "draft": False,
                    "tag_name": args.tag,
                    "target_commitish": args.commit,
                    "make_latest": make_latest(args.tag),
                }
            ).encode(),
            content_type="application/json",
        )
        if status != 200:
            fail(f"publishing the {args.tag} release answered {status}: {payload[:300]!r}")
        print(f"published the {args.tag} release")

    readback(args.tag, args.commit, args.directory, args.asset)


def require_commit(tag: str, commit: str) -> None:
    if not COMMIT.fullmatch(commit or ""):
        fail(f"'{commit}' is not a full commit id")
    now = tag_commit(tag)
    if now != commit:
        fail(f"tag {tag} has moved: the assets were built from {commit} and it names {now} now")


def readback(tag: str, commit: str, directory: str, names: list[str]) -> None:
    """Reading the release back is what proves an upload landed: each expected
    asset is on the published release, non-empty, the size of the local file,
    and, where GitHub reports a digest, the same SHA-256; and the tag still
    names the commit the assets were built from."""
    release = get_json(f"{api_base()}/releases/tags/{urllib.parse.quote(tag, safe='')}")
    if not isinstance(release, dict):
        fail(f"there is no published release for {tag}")
    assets = {asset["name"]: asset for asset in release.get("assets", [])}
    problems = []
    for name in names:
        asset = assets.get(name)
        local = os.path.join(directory, name)
        if asset is None:
            problems.append(f"{name} is missing")
            continue
        size = asset.get("size", 0)
        if size <= 0:
            problems.append(f"{name} is empty")
            continue
        if size != os.path.getsize(local):
            problems.append(f"{name} is {size} bytes on the release and {os.path.getsize(local)} here")
            continue
        if asset_matches(asset, local) is False:
            problems.append(f"{name} on the release does not have the SHA-256 built here")
    if problems:
        fail(f"the {tag} release is not complete: " + "; ".join(problems))
    require_commit(tag, commit)
    print(f"{tag} carries {', '.join(names)}, each whole, and names {commit}")


def command_readback(args: argparse.Namespace) -> None:
    readback(args.tag, args.commit, args.directory, args.asset)


# ---------------------------------------------------------------- main


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="release.py")
    commands = parser.add_subparsers(dest="command", required=True)

    tag = commands.add_parser("tag")
    tag.add_argument("tag")
    tag.set_defaults(run=command_tag)

    toolchain = commands.add_parser("toolchain")
    toolchain.set_defaults(run=command_toolchain)

    source = commands.add_parser("source")
    source.add_argument("--tag", required=True)
    source.add_argument("--commit", required=True)
    source.add_argument("--pristine", action="store_true", help="also refuse ignored files")
    source.add_argument("--pushed", help="the commit a tag push named, which must be --commit")
    source.set_defaults(run=command_source)

    inspect = commands.add_parser("inspect")
    inspect.add_argument("directory")
    inspect.add_argument("--expect", action="append", required=True)
    inspect.set_defaults(run=command_inspect)

    publish = commands.add_parser("publish")
    publish.add_argument("--tag", required=True)
    publish.add_argument("--commit", required=True)
    publish.add_argument("--directory", required=True)
    publish.add_argument("--notes", required=True)
    publish.add_argument("--asset", action="append", required=True)
    publish.set_defaults(run=command_publish)

    back = commands.add_parser("readback")
    back.add_argument("--tag", required=True)
    back.add_argument("--commit", required=True)
    back.add_argument("--directory", required=True)
    back.add_argument("--asset", action="append", required=True)
    back.set_defaults(run=command_readback)

    args = parser.parse_args(argv)
    try:
        args.run(args)
    except Refused as refused:
        print(f"::error::{refused}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
