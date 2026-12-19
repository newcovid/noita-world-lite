"""Build the pinned double-precision Box2D source fork and verify its recorded inputs.

Usage: python -I tools/build_box2d.py [--check] [--out PATH]
The SDK is selected by third_party/Box2D.Double/global.json. No Noita installation is needed.
"""
import argparse
import hashlib
import json
import shutil
import subprocess
from pathlib import Path


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--check", action="store_true",
        help="rebuild and compare the distributed DLL without replacing it",
    )
    parser.add_argument("--out", type=Path, help="output DLL; defaults to NoitaWorldLite/lib/Box2D.NetStandard.dll")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parent.parent
    source = repo / "third_party" / "Box2D.Double"
    manifest = json.loads((source / "source-manifest.json").read_text(encoding="utf-8"))
    for name, expected in manifest["files"].items():
        path = source / name
        if not path.is_file() or digest(path) != expected:
            raise SystemExit(f"source manifest mismatch: {name}")
    actual_sources = {p.relative_to(source).as_posix() for p in source.rglob("*.cs")
                      if "bin" not in p.relative_to(source).parts and "obj" not in p.relative_to(source).parts}
    recorded_sources = {name for name in manifest["files"] if name.endswith(".cs")}
    if actual_sources != recorded_sources:
        raise SystemExit("source manifest does not match the compiled C# file set")
    subprocess.run(
        ["dotnet", "build", "Box2D.Double.csproj", "-c", "Release", "--no-incremental", "-maxcpucount:2", "-v", "q"],
        cwd=source, check=True,
    )
    built = source / "bin" / "Release" / "net8.0" / "Box2D.NetStandard.dll"
    actual = digest(built)
    if actual != manifest["dllSha256"]:
        raise SystemExit(f"built DLL differs from the recorded build: {actual}")
    target = args.out or repo / "NoitaWorldLite" / "lib" / "Box2D.NetStandard.dll"
    if args.check:
        if not target.is_file() or digest(target) != actual:
            raise SystemExit(f"distributed DLL differs from the source build: {target}")
        print(f"Box2D source build matches distributed DLL: SHA-256 {actual}")
    else:
        target.parent.mkdir(parents=True, exist_ok=True)
        if built.resolve() != target.resolve():
            shutil.copyfile(built, target)
        print(f"{target}: SHA-256 {actual}")


if __name__ == "__main__":
    main()
