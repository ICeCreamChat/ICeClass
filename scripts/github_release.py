"""Validate tagged sources and publish verified packages using GitHub CLI."""
from __future__ import annotations

import argparse
import ast
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET


TAG_PATTERN = re.compile(r"v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)", re.ASCII)
MARKER = "<!-- iceclass-github-actions-release -->"
PACKAGE_KINDS = ("classroom", "desktop-windows-x64", "windows-x64", "server")


def version_from_tag(tag):
    if not TAG_PATTERN.fullmatch(tag):
        raise ValueError("Use a stable version tag such as v2.4.0.")
    return tag[1:]


def asset_names(version, archive_signatures=False):
    kinds = PACKAGE_KINDS
    if tuple(map(int, version.split("."))) >= (2, 5, 46):
        kinds = ("windows-x64", "server")
    if tuple(map(int, version.split("."))) >= (2, 5, 5):
        kinds += ("classroom-offline", "desktop-windows-x64-offline")
    signed = [f"ICeClass-{version}-archives.{suffix}" for suffix in ("json", "sig")] if archive_signatures else []
    return [f"ICeClass-{version}-{kind}.zip" for kind in kinds] + signed + [
        f"update-ubuntu-{version}.sh", f"SHA256SUMS-{version}.txt"
    ]


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def release_notes(source, version):
    name = f"发布记录-{version}.md"
    archived = source / "docs/releases" / name
    # The current workflow can still prepare an older, unmodified tag.
    return archived if archived.exists() else source / "docs" / name


def validate_source(source, tag):
    version = version_from_tag(tag)
    versions = {}
    for project in ("Receiver/Receiver.csproj", "Desktop/ICeClass.Desktop.csproj"):
        versions[project] = ET.parse(source / project).findtext("./PropertyGroup/Version")
    server_path = source / "server/version.py"
    if server_path.is_file() or (source / "scripts/UpdateSigning/UpdateSigning.csproj").is_file():
        module = ast.parse(server_path.read_text("utf-8-sig"), filename=str(server_path))
        versions["server/version.py"] = next((ast.literal_eval(statement.value) for statement in module.body
            if isinstance(statement, ast.Assign) and len(statement.targets) == 1
            and isinstance(statement.targets[0], ast.Name) and statement.targets[0].id == "SERVER_VERSION"), None)
    for filename in ("package.json", "package-lock.json"):
        package = json.loads((source / filename).read_text("utf-8-sig"))
        versions[filename] = package.get("version")
        if filename == "package-lock.json":
            versions["package-lock.json packages['']"] = package.get("packages", {}).get("", {}).get("version")
    for name, actual in versions.items():
        if actual != version:
            raise ValueError(f"{tag} does not match {name}: {actual!r}.")
    notes = release_notes(source, version)
    if not notes.is_file() or not notes.read_text("utf-8-sig").strip():
        raise ValueError(f"Missing release notes: {notes}")
    return version


def source_commit(source, tag):
    def resolve(ref):
        return subprocess.check_output(
            ["git", "-C", str(source), "rev-parse", "--verify", ref], text=True
        ).strip()
    head = resolve("HEAD")
    if head != resolve(f"refs/tags/{tag}^{{commit}}"):
        raise ValueError(f"The source checkout is not the commit tagged {tag}.")
    return head


def prepare(source, tag, directory, require_archive_signatures=False):
    version = validate_source(source, tag)
    commit = source_commit(source, tag)
    signed = require_archive_signatures or (source / "scripts/UpdateSigning/UpdateSigning.csproj").is_file()
    names = asset_names(version, signed)
    *archives, update_script, checksum_file = names
    for name in archives:
        if not (source / "dist/release" / name).is_file():
            raise ValueError(f"Missing package: {name}")
    if directory.exists() and any(directory.iterdir()):
        raise ValueError("Use an empty directory for release assets.")
    directory.mkdir(parents=True, exist_ok=True)
    for name in archives:
        shutil.copyfile(source / "dist/release" / name, directory / name)
    # Normalize shell-script newlines when packaging on Windows.
    (directory / update_script).write_text(
        (source / "scripts/update-ubuntu.sh").read_text("utf-8-sig"), encoding="utf-8", newline="\n"
    )
    (directory / checksum_file).write_text(
        "".join(f"{sha256(directory / name)}  {name}\n" for name in names[:-1]),
        encoding="utf-8", newline="\n"
    )
    notes = release_notes(source, version).read_text("utf-8-sig")
    introduction = (
        f"{MARKER}\nGitHub Actions 从 `{tag}`（`{commit}`）自动构建并验证。"
        "安装包和 Ubuntu 更新脚本见附件。可用 `SHA256SUMS` 核对下载文件。\n\n"
    )
    (directory / "release-notes.md").write_text(introduction + notes, encoding="utf-8", newline="\n")
    metadata = {
        "tag": tag, "version": version, "commit": commit,
        "assets": [{"name": name, "size": (directory / name).stat().st_size,
                    "sha256": sha256(directory / name)} for name in names]
    }
    if signed:
        verify_archive_index(directory, version, metadata["assets"])
        metadata["archive_signatures"] = True
    (directory / "release-metadata.json").write_text(
        json.dumps(metadata, indent=2) + "\n", encoding="utf-8", newline="\n"
    )
    return metadata


def verify_archive_index(directory, version, assets):
    manifest = json.loads((directory / f"ICeClass-{version}-archives.json").read_text("utf-8"))
    files = sorted(manifest["files"], key=lambda item: item["name"])
    expected = sorted((asset for asset in assets if asset["name"].endswith(".zip")), key=lambda item: item["name"])
    if (manifest.get("schema") != 1 or manifest.get("purpose") != "iceclass-install-archives"
            or manifest.get("version") != version or files != expected):
        raise ValueError("Signed archive index does not match the packaged ZIPs.")


def verify_assets(directory, tag, require_archive_signatures=False):
    version = version_from_tag(tag)
    metadata = json.loads((directory / "release-metadata.json").read_text("utf-8"))
    if metadata.get("tag") != tag or metadata.get("version") != version:
        raise ValueError("Release metadata does not match the requested tag.")
    if not re.fullmatch(r"[0-9a-f]{40}", metadata.get("commit", "")):
        raise ValueError("Missing source commit.")
    signed = metadata.get("archive_signatures") is True
    if require_archive_signatures and not signed:
        raise ValueError("Missing release archive signatures.")
    names = asset_names(version, signed)
    if [asset["name"] for asset in metadata["assets"]] != names:
        raise ValueError("Unexpected release asset list.")
    for asset in metadata["assets"]:
        path = directory / asset["name"]
        if path.stat().st_size != asset["size"] or sha256(path) != asset["sha256"]:
            raise ValueError(f"Release asset changed after verification: {path.name}")
    checksums = "".join(f"{sha256(directory / name)}  {name}\n" for name in names[:-1])
    if (directory / names[-1]).read_text("utf-8") != checksums:
        raise ValueError("Checksum list does not match release assets.")
    if not (directory / "release-notes.md").read_text("utf-8").startswith(MARKER):
        raise ValueError("Missing generated release notes.")
    if signed:
        verify_archive_index(directory, version, metadata["assets"])
    return metadata


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True, encoding="utf-8").strip()


def gh_json(*args):
    return json.loads(gh(*args))


def list_releases(repo):
    pages = gh_json("api", "--paginate", "--slurp", f"repos/{repo}/releases?per_page=100")
    return [release for page in pages for release in page]


def publish(directory, tag, repo, require_archive_signatures=False):
    metadata = verify_assets(directory, tag, require_archive_signatures)
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repo):
        raise ValueError("Use an owner/repository name.")
    commit = gh_json("api", f"repos/{repo}/commits/{tag}")["sha"]
    if commit != metadata["commit"]:
        raise ValueError("The remote tag moved after the build; refusing to publish.")
    releases = list_releases(repo)
    existing = [release for release in releases if release["tag_name"] == tag]
    if len(existing) > 1:
        raise ValueError("More than one release uses this tag.")
    if existing and (not existing[0]["draft"] or MARKER not in (existing[0].get("body") or "")):
        raise ValueError("This tag already has a release; published releases and unrelated drafts are never overwritten.")
    title = f"ICeClass 班伴 {metadata['version']}"
    notes = str(directory / "release-notes.md")
    if not existing:
        # Use the creation response: the releases list can briefly omit a new draft.
        created = gh_json(
            "api", "--method", "POST", f"repos/{repo}/releases",
            "-f", f"tag_name={tag}", "-f", f"name={title}",
            "-F", "draft=true", "-F", f"body=@{notes}"
        )
        if (created.get("tag_name") != tag or not created.get("draft")
                or not created.get("id") or MARKER not in (created.get("body") or "")):
            raise ValueError("GitHub did not return the requested draft.")
        existing = [created]
    else:
        gh("release", "edit", tag, "--repo", repo, "--draft", "--title", title, "--notes-file", notes)
    # The tag endpoint excludes drafts, including with a workflow's GITHUB_TOKEN.
    release_endpoint = f"repos/{repo}/releases/{existing[0]['id']}"
    gh("release", "upload", tag, "--repo", repo, "--clobber",
       *(str(directory / asset["name"]) for asset in metadata["assets"]))
    uploaded = gh_json("api", release_endpoint)
    if not uploaded["draft"]:
        raise ValueError("The release must remain a draft until all assets are verified.")
    remote_assets = {asset["name"]: asset for asset in uploaded["assets"]}
    if set(remote_assets) != {asset["name"] for asset in metadata["assets"]}:
        raise ValueError("Uploaded release assets are incomplete or unexpected; the release remains a draft.")
    for asset in metadata["assets"]:
        remote = remote_assets[asset["name"]]
        if (remote["state"] != "uploaded" or remote["size"] != asset["size"]
                or remote.get("digest") != f"sha256:{asset['sha256']}"):
            raise ValueError(f"Uploaded asset verification failed: {asset['name']}; the release remains a draft.")
    version_parts = lambda value: tuple(map(int, value[1:].split(".")))
    newer_exists = any(
        not release["draft"] and not release["prerelease"]
        and TAG_PATTERN.fullmatch(release["tag_name"])
        and version_parts(release["tag_name"]) > version_parts(tag)
        for release in releases
    )
    gh("release", "edit", tag, "--repo", repo, "--draft=false",
       "--latest=false" if newer_exists else "--latest")
    published = gh_json("api", release_endpoint)
    if published["draft"]:
        raise ValueError("GitHub did not publish the release.")
    return published["html_url"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("validate", "prepare", "publish"))
    parser.add_argument("--tag", required=True)
    parser.add_argument("--source", type=Path, default=Path("."))
    parser.add_argument("--directory", type=Path, default=Path("release-assets"))
    parser.add_argument("--output", type=Path)
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", ""))
    parser.add_argument("--require-archive-signatures", action="store_true")
    args = parser.parse_args()
    if args.command == "validate":
        version = validate_source(args.source, args.tag)
        commit = source_commit(args.source, args.tag)
        if args.output:
            with args.output.open("a", encoding="utf-8", newline="\n") as output:
                output.write(f"version={version}\ncommit={commit}\n")
        print(f"Validated {args.tag} at {commit}")
    elif args.command == "prepare":
        metadata = prepare(args.source, args.tag, args.directory, args.require_archive_signatures)
        print(f"Prepared {len(metadata['assets'])} verified assets for {args.tag}")
    else:
        url = publish(args.directory, args.tag, args.repo, args.require_archive_signatures)
        print(f"Published {args.tag}: {url}")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with Path(summary).open("a", encoding="utf-8") as output:
                output.write(f"Published [{args.tag}]({url}) with verified assets.\n")


if __name__ == "__main__":
    main()
