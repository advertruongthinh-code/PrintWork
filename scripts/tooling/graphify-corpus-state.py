#!/usr/bin/env python3
"""Compute deterministic structural and semantic corpus fingerprints."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

from graphify.detect import detect


def digest(root: Path, paths: list[Path]) -> str:
    output = hashlib.sha256()
    for path in sorted({p.resolve() for p in paths if p.is_file()}, key=lambda p: p.as_posix().lower()):
        try:
            relative = path.relative_to(root).as_posix()
        except ValueError:
            relative = path.as_posix()
        output.update(relative.encode("utf-8", errors="surrogatepass"))
        output.update(b"\0")
        with path.open("rb") as stream:
            while chunk := stream.read(1024 * 1024):
                output.update(chunk)
        output.update(b"\0")
    return output.hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", required=True)
    args = parser.parse_args()
    root = Path(args.root).resolve()
    result = detect(root)
    files = result.get("files", {})
    def source_path(value: str) -> Path:
        path = Path(value)
        return path if path.is_absolute() else root / path

    code = [source_path(p) for p in files.get("code", [])]
    semantic = [source_path(p) for kind in ("document", "paper", "image", "video") for p in files.get(kind, [])]
    print(
        json.dumps(
            {
                "codeFingerprint": digest(root, code),
                "semanticFingerprint": digest(root, semantic),
                "codeFiles": len(code),
                "semanticFiles": len(semantic),
                "codePaths": [str(p) for p in code],
                "semanticPaths": [str(p) for p in semantic],
            },
            # PowerShell captures native stdout through the active Windows code
            # page. Escaping non-ASCII keeps this JSON portable even when that
            # code page is cp1252; ConvertFrom-Json restores the original text.
            ensure_ascii=True,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
