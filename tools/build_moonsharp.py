"""Rebuild the bounded, on-demand MoonSharp stack patch from the pinned NuGet input.

The package cache path comes from MoonSharpPackagePath in NoitaWorld.local.props.
Use --fetch once to download it, --check to verify the distributed DLL, and --out
to write an independent output. Mono.Cecil is a development dependency only.
"""
import argparse
import hashlib
import importlib.util
import json
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile
from pathlib import Path

_local_spec = importlib.util.spec_from_file_location("nwl_local_paths", Path(__file__).with_name("local_paths.py"))
local_paths = importlib.util.module_from_spec(_local_spec)
_local_spec.loader.exec_module(local_paths)


def digest(path):
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", type=Path, help="pinned MoonSharp 2.0.0 nupkg; overrides local configuration")
    parser.add_argument(
        "--fetch", action="store_true",
        help="download the pinned package when the configured cache is absent",
    )
    parser.add_argument(
        "--check", action="store_true",
        help="compare the rebuilt DLL without replacing the distributed file",
    )
    parser.add_argument("--out", type=Path, help="output DLL; defaults to NoitaWorldLite/lib/MoonSharp.Interpreter.dll")
    args = parser.parse_args()
    repo = Path(__file__).resolve().parent.parent
    manifest = json.loads((repo / "third_party/MoonSharp.Stack/source-manifest.json").read_text(encoding="utf-8"))
    package = args.package or local_paths.path("MoonSharpPackagePath")
    if package is None:
        raise SystemExit("Set MoonSharpPackagePath in NoitaWorld.local.props or pass --package.")
    package = package.resolve()
    if not package.is_file():
        if not args.fetch:
            raise SystemExit("Pinned package cache is absent; pass --fetch once to download it.")
        package.parent.mkdir(parents=True, exist_ok=True)
        partial = package.with_suffix(package.suffix + ".partial")
        with urllib.request.urlopen(manifest["packageUrl"], timeout=45) as response, partial.open("wb") as target:
            shutil.copyfileobj(response, target)
        if digest(partial) != manifest["packageSha256"]:
            raise SystemExit("Downloaded package archive hash differs from the pinned input.")
        partial.replace(package)
    if digest(package) != manifest["packageSha256"]:
        raise SystemExit("Package archive hash differs from the pinned input.")
    project = repo / "tools/NoitaWorld.MoonSharpStack"
    target = (args.out or repo / "NoitaWorldLite/lib/MoonSharp.Interpreter.dll").resolve()
    with tempfile.TemporaryDirectory(prefix="moonsharp-stack-", dir=package.parent) as work:
        work = Path(work)
        if work.resolve().parent != package.parent:
            raise SystemExit("Temporary patch directory is outside the configured cache.")
        source, built = work / "upstream.dll", work / "patched.dll"
        with zipfile.ZipFile(package) as archive:
            source.write_bytes(archive.read(manifest["upstreamDll"]))
        if digest(source) != manifest["upstreamDllSha256"]:
            raise SystemExit("The package does not contain the pinned upstream DLL.")
        subprocess.run(["dotnet", "run", "--project", str(project), "-c", "Release", "--", str(source), str(built)],
                       cwd=project, check=True)
        if digest(built) != manifest["dllSha256"]:
            raise SystemExit("Patched DLL does not match the recorded reproducible output.")
        if args.check:
            if not target.is_file() or digest(target) != manifest["dllSha256"]:
                raise SystemExit("Distributed DLL differs from the reproducible patch.")
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            pending = target.with_suffix(target.suffix + ".new")
            shutil.copyfile(built, pending)
            pending.replace(target)
    print(f"MoonSharp stack patch verified: {manifest['dllSha256']}")


if __name__ == "__main__":
    main()
