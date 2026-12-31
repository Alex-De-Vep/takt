#!/usr/bin/env python3
"""Build a static TinyASR C library for an installed Rust target. No model files."""
from pathlib import Path
import argparse
import hashlib
import os
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
REVISION = "c2e03f26442ab2e4b9e14c3919a85eede2f86d84"
UPSTREAM = "https://github.com/dkaraush/tinyasr.git"


def sources(folder):
    # Only materialize library sources. The full upstream tree contains all weights.
    def git(*args):
        return subprocess.check_output(["git", "-C", folder, *args], text=True).strip()

    git("init", "--quiet")
    git("remote", "add", "origin", UPSTREAM)
    git("config", "remote.origin.promisor", "true")
    git("config", "remote.origin.partialclonefilter", "blob:none")
    git("fetch", "--quiet", "--no-tags", "--depth=1", "--filter=blob:none", "origin", REVISION)
    if git("rev-parse", "FETCH_HEAD") != REVISION:
        raise SystemExit("Unexpected TinyASR revision")
    git("checkout", REVISION, "--", "src", "include", "Cargo.toml", "LICENSE")
    if (folder / "include/tinyasr.h").read_bytes() != (ROOT / "include/tinyasr.h").read_bytes():
        raise SystemExit("TinyASR C header does not match the pinned library")
    if 'license = "Apache-2.0"' not in (folder / "Cargo.toml").read_text():
        raise SystemExit("Review the TinyASR license before building")


def build(target, output):
    # Xcode may invoke this phase again for another configuration or DerivedData root.
    stamp = output.with_suffix(".stamp")
    key = hashlib.sha256(Path(__file__).read_bytes() + (ROOT / "include/tinyasr.h").read_bytes()
                         + target.encode() + os.getenv("MACOSX_DEPLOYMENT_TARGET", "").encode()).hexdigest()
    if output.is_file() and stamp.is_file() and stamp.read_text() == key:
        return
    rustc = os.getenv("RUSTC") or shutil.which("rustc") or Path.home() / ".cargo/bin/rustc"
    if not shutil.which(str(rustc)):
        raise SystemExit("Install stable Rust or set RUSTC to the rustc executable. See apps/macos/README.md.")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        folder = Path(tmp)
        sources(folder)
        # This revision has no Cargo dependencies. Match its release profile and enable the C ABI.
        subprocess.run([rustc, "--edition=2024", "--crate-name=tinyasr", "--crate-type=staticlib",
                        "--target", target, "--cfg", 'feature="std"', "--cfg", 'feature="c-api"',
                        "-Copt-level=3", "-Clto=thin", "-Ccodegen-units=1", "-Cpanic=abort",
                        "--remap-path-prefix", f"{folder}=tinyasr", "src/lib.rs", "-o", "libtinyasr.a"],
                       cwd=folder, check=True)
        os.replace(folder / "libtinyasr.a", output)
        stamp.write_text(key)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--target", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    build(args.target, args.output.resolve())
