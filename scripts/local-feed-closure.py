#!/usr/bin/env python3
"""Print the Muonroi core projects that must be packed into the local feed.

The demo references Muonroi.* packages at the 3.1.0-dev placeholder (see
docs/LOCAL-NUGET-FEED.md). Those packages are not on nuget.org yet, so the
feed must contain not only the directly referenced packages but their whole
Muonroi transitive closure: when a core project is packed, its
ProjectReferences become package dependencies at the same version, and
restore fails if any of them is missing from the feed.

Usage:
    local-feed-closure.py <core-repo-dir> <demo-repo-dir>

Output: one core .csproj path per line, sorted. Diagnostics go to stderr.
Exit code 1 when a referenced Muonroi package has no project in the core
repo (that would mean the demo references something the core cannot pack).
"""

import re
import sys
from pathlib import Path

PACKAGE_REF = re.compile(r'<PackageReference\s+Include="(?P<id>[^"]+)"')
PROJECT_REF = re.compile(r'<ProjectReference\s+Include="(?P<path>[^"]+)"')
PACKAGE_ID = re.compile(r'<PackageId>\s*(?P<id>[^<]+?)\s*</PackageId>')


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig", errors="replace")


def core_projects(core: Path) -> dict[str, Path]:
    """Map package id (lowercase) -> csproj, for every project under src/."""
    by_id: dict[str, Path] = {}
    for csproj in sorted((core / "src").glob("*/*.csproj")):
        match = PACKAGE_ID.search(read(csproj))
        package_id = match.group("id") if match else csproj.stem
        by_id[package_id.lower()] = csproj
    return by_id


def demo_references(demo: Path) -> set[str]:
    """Muonroi.* package ids referenced directly by the demo projects."""
    refs: set[str] = set()
    for csproj in sorted(demo.glob("backend/**/*.csproj")):
        for match in PACKAGE_REF.finditer(read(csproj)):
            if match.group("id").lower().startswith("muonroi."):
                refs.add(match.group("id"))
    return refs


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    core, demo = Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()
    by_id = core_projects(core)
    if not by_id:
        print(f"error: no core projects found under {core}/src", file=sys.stderr)
        return 1

    # Breadth-first closure over ProjectReferences (and any Muonroi
    # PackageReferences a core project declares instead of a project ref).
    queue = sorted(demo_references(demo))
    seen: dict[str, Path] = {}
    missing: list[str] = []
    while queue:
        package_id = queue.pop(0)
        key = package_id.lower()
        if key in seen:
            continue
        csproj = by_id.get(key)
        if csproj is None:
            missing.append(package_id)
            continue
        seen[key] = csproj
        text = read(csproj)
        for match in PROJECT_REF.finditer(text):
            ref = (csproj.parent / match.group("path").replace("\\", "/")).resolve()
            if ref.exists():
                queue.append(ref.stem)
        for match in PACKAGE_REF.finditer(text):
            if match.group("id").lower().startswith("muonroi."):
                queue.append(match.group("id"))

    if missing:
        print(
            "error: demo references Muonroi packages with no project in the "
            f"core repo: {', '.join(sorted(missing))}",
            file=sys.stderr,
        )
        return 1

    for csproj in sorted(seen.values()):
        print(csproj)
    print(f"# {len(seen)} packages in closure", file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
