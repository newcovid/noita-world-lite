"""Resolve local installation paths for building Noita World Lite and verifying bundled libraries.

Each value comes from NoitaWorld.local.props (the first one found from the repository upwards),
else from an environment variable of the same name, else from the Steam default below.
MSBuild reads the same file through Directory.Build.props.

usage: python -I tools/local_paths.py <Name>     prints the value (an empty line when unset)
       python -I tools/local_paths.py            prints every configured name, its value, and its source
"""
import os
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
FILE = "NoitaWorld.local.props"


def _steam():
    """Steam's installation folder as recorded by the Steam client, else the platform default."""
    try:
        import winreg
    except ImportError:
        winreg = None
    if winreg is not None:
        for hive, key, name in (
            (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
            (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
        ):
            try:
                with winreg.OpenKey(hive, key) as handle:
                    value = winreg.QueryValueEx(handle, name)[0]
            except OSError:
                continue
            if value:
                return Path(os.path.normpath(value))
    programs = os.environ.get("ProgramFiles(x86)") or os.environ.get("ProgramFiles")
    if programs:
        return Path(programs) / "Steam"
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support" / "Steam"
    return Path.home() / ".local" / "share" / "Steam"


STEAM = _steam()
DEFAULTS = {
    "TModLoaderPath": str(STEAM / "steamapps" / "common" / "tModLoader"),
    "NoitaInstallDir": str(STEAM / "steamapps" / "common" / "Noita"),
    "MoonSharpPackagePath": "",
}
ALIASES = {"NoitaInstallDir": "NOITA_INSTALL_DIR"}


def props_file(root=ROOT):
    for folder in (root, *root.parents):
        candidate = folder / FILE
        if candidate.is_file():
            return candidate
    return None


def _props(path):
    if path is None:
        return {}
    values = {}
    for group in ET.parse(path).getroot():
        if group.tag.rsplit("}", 1)[-1] != "PropertyGroup":
            continue
        for element in group:
            values[element.tag.rsplit("}", 1)[-1]] = (element.text or "").strip()
    return values


def source(name):
    """Return (value, where_it_came_from)."""
    config = props_file(ROOT)
    value = _props(config).get(name)
    if value:
        return value, str(config)
    for variable in (name, ALIASES.get(name)):
        if variable and os.environ.get(variable):
            return os.environ[variable], "environment " + variable
    return DEFAULTS.get(name, ""), "default"


def get(name):
    return source(name)[0]


def path(name):
    value = get(name)
    return Path(value) if value else None


if __name__ == "__main__":
    if len(sys.argv) > 1:
        print(get(sys.argv[1]))
    else:
        for key in DEFAULTS:
            value, where = source(key)
            print(f"{key} = {value}  ({where})")
