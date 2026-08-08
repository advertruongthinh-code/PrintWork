#!/usr/bin/env python3
"""Detect Serena languages using the pinned Serena package's own matchers."""

from __future__ import annotations

import argparse
import json
import subprocess
from pathlib import Path

from solidlsp.ls_config import Language


def git_visible_files(root: Path) -> list[Path]:
    proc = subprocess.run(
        ["git", "-C", str(root), "ls-files", "--cached", "--others", "--exclude-standard"],
        check=True,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    # Shared agent prose and generated graph artifacts are not application
    # languages. Counting them would install language servers merely because a
    # skill contains an example snippet or HTML asset.
    excluded_roots = {".agents", "docs", "graphify-out"}
    return [
        root / line
        for line in proc.stdout.splitlines()
        if line
        and Path(line).parts
        and Path(line).parts[0].lower() not in excluded_roots
        and (root / line).is_file()
    ]


def descriptors(root: Path, files: list[Path]) -> dict[str, bool]:
    names = {p.name.lower() for p in files}
    package_text = ""
    package = root / "package.json"
    if package.is_file():
        package_text = package.read_text(encoding="utf-8", errors="replace").lower()
    return {
        "angular": "angular.json" in names or '"@angular/' in package_text,
        "svelte": "svelte.config.js" in names or "svelte.config.ts" in names or '"svelte"' in package_text,
        "vue": any(p.suffix.lower() == ".vue" for p in files) or '"vue"' in package_text,
        "typescript": any(p.suffix.lower() in {".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs"} for p in files),
        "matlab": any(p.suffix.lower() in {".mlx", ".slx", ".mat"} for p in files),
        "ansible": "ansible.cfg" in names or any("/roles/" in f"/{p.relative_to(root).as_posix()}/" for p in files),
    }


def detect(root: Path) -> dict[str, object]:
    files = git_visible_files(root)
    matched: dict[str, list[str]] = {}
    for language in Language:
        matcher = language.get_source_fn_matcher()
        hits = []
        for file in files:
            try:
                if matcher.is_relevant_filename(file.name):
                    hits.append(file.relative_to(root).as_posix())
            except (OSError, ValueError):
                continue
        if hits:
            matched[language.value] = hits

    desc = descriptors(root, files)
    conflicts: list[str] = []

    # Framework servers subsume generic TypeScript/HTML for their component files.
    if desc["angular"]:
        matched.pop("typescript", None)
        matched.pop("html", None)
        matched.setdefault("angular", ["angular.json"])
    else:
        matched.pop("angular", None)
    if desc["svelte"]:
        matched.setdefault("svelte", ["svelte descriptor"])
    else:
        matched.pop("svelte", None)
    if desc["vue"]:
        matched.setdefault("vue", [".vue files"])
    else:
        matched.pop("vue", None)
    if not desc["ansible"]:
        matched.pop("ansible", None)

    # Serena intentionally has overlapping .m matchers. Choose only when a descriptor exists.
    m_files = [p for p in files if p.suffix.lower() == ".m"]
    if m_files and "matlab" in matched and "cpp" in matched:
        if desc["matlab"]:
            matched.pop("cpp", None)
        else:
            matched.pop("matlab", None)
            conflicts.append(".m matched MATLAB and C/C++; selected cpp because no MATLAB descriptor was found")

    # Prefer one default implementation for alternative servers.
    alternatives = {
        "python_jedi": "python",
        "python_pyrefly": "python",
        "python_ty": "python",
        "typescript_vts": "typescript",
        "csharp_omnisharp": "csharp",
        "ruby_solargraph": "ruby",
        "php_phpactor": "php",
        "php_phpantom": "php",
        "cpp_ccls": "cpp",
    }
    for alternate, primary in alternatives.items():
        if primary in matched:
            matched.pop(alternate, None)

    priority = ["angular", "svelte", "vue", "typescript", "python", "powershell", "html", "scss", "json", "yaml", "toml", "markdown"]
    languages = sorted(matched, key=lambda value: (priority.index(value) if value in priority else len(priority), value))
    return {
        "languages": languages,
        "matches": {key: matched[key] for key in languages},
        "conflicts": conflicts,
        "fileCount": len(files),
        "mappingSource": "solidlsp.ls_config.Language.get_source_fn_matcher",
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", required=True)
    args = parser.parse_args()
    print(json.dumps(detect(Path(args.root).resolve()), ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
