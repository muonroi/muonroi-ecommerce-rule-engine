#!/usr/bin/env bash
# Build the local NuGet feed for the Muonroi 3.1.0-dev placeholder packages.
#
# The demo references Muonroi.* 3.1.0-dev (DecisionTrace, Collect hit
# policies, idempotency/limits, GoldenSet, PDF master-detail/AcroForm/
# Excel-Word) which is not published to nuget.org yet. This script packs the
# exact package closure the demo needs from a pinned muonroi-building-block
# commit into ./local-feed; the repo-root nuget.config resolves Muonroi.*
# from there and everything else from nuget.org.
#
# Usage:
#   scripts/build-local-feed.sh [--core DIR] [--ref REF] [--version VER]
#                               [--out DIR] [--keep-cache]
#
# Defaults: core = $MUONROI_CORE_DIR or ../muonroi-bb-core next to this repo,
# ref = 9d53f86c (core/wave15-oracle-audit-exclude on develop 81d2f6f3),
# version = 3.1.0-dev, out = ./local-feed.
#
# The core checkout is never modified: the pinned ref is packed from a
# temporary git worktree that is removed afterwards. Re-packing the same
# version replaces the .nupkg files; the matching entries in the global
# NuGet cache are dropped so the next restore picks up the new bits
# (pass --keep-cache to skip that).
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CORE_DIR="${MUONROI_CORE_DIR:-$REPO_DIR/../muonroi-bb-core}"
CORE_REF="9d53f86cdcdb523ab315550ff147dc7d159dc8f6"
VERSION="3.1.0-dev"
OUT_DIR="$REPO_DIR/local-feed"
CLEAR_CACHE=1

while [[ $# -gt 0 ]]; do
  case "$1" in
    --core) CORE_DIR="$2"; shift 2 ;;
    --ref) CORE_REF="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    --out) OUT_DIR="$2"; shift 2 ;;
    --keep-cache) CLEAR_CACHE=0; shift ;;
    -h|--help) sed -n '2,25p' "${BASH_SOURCE[0]}"; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

command -v dotnet >/dev/null || export PATH="$HOME/.dotnet:$PATH"
command -v dotnet >/dev/null || { echo "error: dotnet SDK not found" >&2; exit 1; }
command -v python3 >/dev/null || { echo "error: python3 not found" >&2; exit 1; }
[[ -d "$CORE_DIR/.git" || -f "$CORE_DIR/.git" ]] || {
  echo "error: core repo not found at $CORE_DIR (use --core or MUONROI_CORE_DIR)" >&2
  exit 1
}
CORE_DIR="$(cd "$CORE_DIR" && pwd)"

# Resolve the pinned ref; fetch develop once if the object is unknown
# (fresh clones may not have the merge commit yet).
if ! git -C "$CORE_DIR" cat-file -e "$CORE_REF^{commit}" 2>/dev/null; then
  echo "core ref $CORE_REF not present locally, fetching develop..."
  git -C "$CORE_DIR" fetch origin develop
fi
CORE_SHA="$(git -C "$CORE_DIR" rev-parse "$CORE_REF^{commit}")"
echo "Packing Muonroi $VERSION from $CORE_DIR @ $CORE_SHA"

WORKTREE="$(mktemp -d "${TMPDIR:-/tmp}/muonroi-core-feed.XXXXXX")"
cleanup() {
  git -C "$CORE_DIR" worktree remove --force "$WORKTREE" 2>/dev/null || rm -rf "$WORKTREE"
}
trap cleanup EXIT
git -C "$CORE_DIR" worktree add --detach --quiet "$WORKTREE" "$CORE_SHA"

mapfile -t PROJECTS < <(python3 "$REPO_DIR/scripts/local-feed-closure.py" "$WORKTREE" "$REPO_DIR")
[[ ${#PROJECTS[@]} -gt 0 ]] || { echo "error: empty package closure" >&2; exit 1; }
echo "Closure: ${#PROJECTS[@]} packages"

mkdir -p "$OUT_DIR"
rm -f "$OUT_DIR"/*.nupkg
for project in "${PROJECTS[@]}"; do
  echo "pack $(basename "$project" .csproj) $VERSION"
  # GeneratePackageOnBuild=false: several core projects set it, which makes
  # a plain `dotnet pack` fail with NU5026 (dll not yet on disk).
  dotnet pack "$project" -c Release --nologo -v q \
    -p:Version="$VERSION" -p:PackageVersion="$VERSION" \
    -p:GeneratePackageOnBuild=false \
    --output "$OUT_DIR" >/dev/null
done

# Record exactly what this feed was built from; checked in docs, and the
# file itself is gitignored together with the .nupkg files.
{
  echo "version=$VERSION"
  echo "core_repo=muonroi/muonroi-building-block"
  echo "core_ref=$CORE_REF"
  echo "core_sha=$CORE_SHA"
  echo "projects=${#PROJECTS[@]}"
  echo "packages=$(ls "$OUT_DIR"/*.nupkg | wc -l)"
  ls "$OUT_DIR"/*.nupkg | xargs -n1 basename | sort
} > "$OUT_DIR/feed-manifest.txt"

if [[ "$CLEAR_CACHE" -eq 1 ]]; then
  # Same-version repack: NuGet would otherwise keep serving the previously
  # extracted bits from the global packages folder.
  NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
  if [[ -d "$NUGET_PACKAGES" ]]; then
    find "$NUGET_PACKAGES" -maxdepth 2 -type d -path "*/muonroi*/$VERSION" \
      -exec rm -rf {} + 2>/dev/null || true
  fi
fi

echo "Feed ready: $OUT_DIR ($(ls "$OUT_DIR"/*.nupkg | wc -l) packages, manifest in feed-manifest.txt)"
echo "Next: dotnet restore backend/MuonroiRuleEngine.sln"
