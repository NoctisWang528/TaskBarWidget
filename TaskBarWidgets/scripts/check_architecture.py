"""Check product module boundaries without a Git checkout or a compiler database."""

import argparse
from graphlib import CycleError, TopologicalSorter
import os
from pathlib import Path
import posixpath
import re
import sys
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]
# The host composes features. Shared code must never reach back into a consumer.
NATIVE = {
    "trafficmonitor": {"builtins", "cards", "include", "ipc"},
    "cards": {"ipc"},
    "builtins": {"include", "ipc", "yyjson"},
    "openhardwaremonitorapi": {"include"},
    "peripheralprobe": {"yyjson"},
    "updater": {"include", "yyjson"},
    "ipc": set(),
    "include": set(),
    "yyjson": set(),
}
MANAGED = {
    "media": {"lyrics.core", "contracts"},
    "ui": {"contracts"},
    "lyrics.core": {"dependencies/lyricify.lyrics.helper"},
    "peripheralhost": {"dependencies/vigilwatt"},
}
INCLUDE = re.compile(r'^\s*#\s*include\s*["<]([^">]+)[">]', re.MULTILINE)
IGNORED = {"bin", "obj", "x64", "debug", "release", "tests", ".vs"}


def normalized(path):
    return posixpath.normpath(path.replace("\\", "/")).casefold()


def native_module(path):
    if path.startswith("builtins/utilities/yyjson/"):
        return "yyjson"  # vendored C library, independent of the built-in providers
    return path.split("/", 1)[0]


def native_sources(root):
    for directory, children, files in os.walk(root):
        children[:] = [name for name in children if name.casefold() not in IGNORED]
        for name in files:
            if Path(name).suffix.lower() in {".c", ".cpp", ".h", ".hpp", ".inl"}:
                yield Path(directory, name)


def check_native(root, edges, errors):
    sources = {normalized(str(p.relative_to(root))): p for p in native_sources(root)}
    by_name = {}
    for path in sources:
        by_name.setdefault(posixpath.basename(path), []).append(path)
    for path, source in sources.items():
        owner = native_module(path)
        if owner not in NATIVE:
            errors.append(f"Native/{path}: no owner in NATIVE")
            continue
        if path.endswith("/plugininterface.h") and path != "include/plugininterface.h":
            errors.append(f"Native/{path}: duplicate ABI, use Native/include/PluginInterface.h")
        # The project uses local paths, Native/include and a few bare header names.
        # System and generated SDK headers are resolved by the integration build.
        code = source.read_text(encoding="utf-8-sig", errors="replace")
        if owner == "trafficmonitor" and re.search(
                r"(?m)^\s*(?:class\s+(?:COptionsDlg|CPluginManagerDlg|CPluginUpdateHelper)\b"
                r"|#\s*define\s+WM_SETTINGS_APPLIED\b)", code):
            errors.append(f"Native/{path}: retired settings path, route commands through NativeMediaHost.OpenSettings")
        if owner == "trafficmonitor" and path.endswith("settingsbridge.h"):
            # A derived color and the retired hover window have no editable state.
            for retired in ("taskbar.transparent_color", "show_battery_in_tooltip"):
                if f'"{retired}"' in code:
                    errors.append(f"Native/{path}: obsolete settings control {retired}")
        for match in INCLUDE.finditer(code):
            name = normalized(match[1])
            if owner in {"cards", "ipc"} and re.fullmatch(r"afx\w*\.h", name):
                errors.append(f"Native/{path}: {owner} must not depend on MFC ({name})")
            candidates = [normalized(posixpath.join(posixpath.dirname(path), name)),
                          normalized(owner + "/" + name), normalized("include/" + name), name]
            if len(by_name.get(name, [])) == 1:
                candidates.extend(by_name[name])
            target = next((p for p in candidates if p in sources), None)
            if target is None:
                if name.startswith("../"):
                    errors.append(f"Native/{path}: unresolved relative include {match[1]}")
                continue
            dependency = native_module(target)
            if dependency == owner:
                continue
            edges.add((owner, dependency))
            if dependency not in NATIVE[owner] or (dependency == "cards" and target != "cards/cardhost.h"):
                line = code.count("\n", 0, match.start(1)) + 1
                errors.append(f"Native/{path}:{line}: forbidden include {match[1]} ({owner} -> {dependency})")


def check_managed(root, edges, errors):
    for project in root.glob("*/*.csproj"):
        owner = project.parent.name.casefold()
        if owner in {"ui.tests", "scripts"}:
            continue
        if owner not in MANAGED:
            errors.append(f"{project.name}: no owner in MANAGED")
            continue
        tree = ElementTree.parse(project)
        vigil_root = tree.findtext(".//VigilRoot")
        for item in tree.iter():
            kind = item.tag.split("}")[-1]
            if kind not in {"Compile", "ProjectReference"}:
                continue
            for value in item.get("Include", "").split(";"):
                if not value:
                    continue
                if vigil_root and owner == "peripheralhost":
                    value = value.replace("$(VigilRoot)", vigil_root)
                path = normalized(owner + "/" + value)
                if owner == "peripheralhost" and path == "tests/peripheralhost.tests/selftest.cs":
                    continue  # linked by the shipped --self-test command
                parts = path.split("/")
                dependency = "/".join(parts[:2]) if parts[0] == "dependencies" else parts[0]
                if dependency == owner and kind == "Compile" and "$(" not in path:
                    continue
                edges.add((owner, dependency))
                if dependency not in MANAGED[owner] or "$(" in path or (
                        kind == "Compile" and dependency in MANAGED):
                    errors.append(f"{project.name}: forbidden {kind} {value} ({owner} -> {dependency})")


def check_cycles(edges, errors):
    graph = TopologicalSorter()
    for owner, dependency in sorted(edges):
        graph.add(owner, dependency)
    try:
        graph.prepare()
    except CycleError as error:
        errors.append("Module cycle: " + " -> ".join(error.args[1]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--graph", action="store_true", help="Print direct source and project dependencies")
    args = parser.parse_args()
    edges, errors = set(), []
    check_native(ROOT / "Native", edges, errors)
    check_managed(ROOT, edges, errors)
    check_cycles(edges, errors)
    if args.graph:
        for owner, dependency in sorted(edges):
            print(f"{owner} -> {dependency}")
    if errors:
        for error in sorted(errors):
            print(error, file=sys.stderr)
        return 1
    print(f"Architecture check passed ({len(edges)} direct module dependencies).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
