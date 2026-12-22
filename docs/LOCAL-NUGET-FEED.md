# Local NuGet feed — Muonroi 3.1.0-dev

The demo now runs on the next core release before it is published:
DecisionTrace explanation tree, full DMN hit policies (Collect
sum/min/max/count, Any, RuleOrder, OutputOrder), rule idempotency +
execution limits, GoldenSet (`Muonroi.RuleEngine.Testing`), and the PDF
master-detail report / fillable AcroForm / Excel-Word export. None of that
is in the public Muonroi 3.0.0 packages, so every `Muonroi.*`
`PackageReference` in the demo points at the placeholder version
**`3.1.0-dev`** and resolves from a local feed built from a pinned core
commit. Nothing switches to `ProjectReference`; the demo keeps consuming
the core exactly like an external customer would.

## Build the feed (once, and whenever the core pin moves)

Prerequisite: a checkout of `muonroi/muonroi-building-block` next to this
repo (default `../muonroi-bb-core`, override with `--core` /
`MUONROI_CORE_DIR`) that contains the pinned commit.

```bash
scripts/build-local-feed.sh
dotnet restore backend/MuonroiRuleEngine.sln
dotnet build backend/MuonroiRuleEngine.sln
```

What the script does:

1. Pins core commit **`903d3c60`** (branch `core/pdf-nested-anchor` on top
   of `develop` `1d19d1b2` (which includes the `182ab6fa` merge: DecisionTrace + hit policies +
   idempotency/limits + PDF master-detail/AcroForm/export + nested report
   grouping + placeholder-anchored form fields). Re-pin to the merge commit
   once that branch lands on `develop`. Override with `--ref`.
2. Computes the package closure with `scripts/local-feed-closure.py`:
   every `Muonroi.*` package the demo references (Api + Tests projects),
   plus the transitive Muonroi closure, because packed `ProjectReference`s
   become package dependencies at the same version and restore fails if
   any of them is absent. At the current pin that is 57 projects producing **56 packages**
   (`Muonroi.Pdf.SourceGenerators` is `IsPackable=false`; its analyzer
   rides inside the `Muonroi.Pdf` package).
3. Packs each project in Release at version `3.1.0-dev` from a temporary
   git worktree of the pinned commit — the core checkout itself is never
   modified — into `local-feed/`, and writes `local-feed/feed-manifest.txt`
   (version, core SHA, package list).
4. Drops the matching `3.1.0-dev` entries from the global NuGet cache, so
   re-packing the same version is actually picked up by the next restore
   (`--keep-cache` skips this).

The `.nupkg` files and the manifest are gitignored; only
`local-feed/README.md`, the script, and `nuget.config` are committed.

## Mixed pin (2026-12-22, branch p7-e-security-enterprise)

Five packages were repacked from muonroi-building-block `develop`
**`1d19d1b2`** (SecurityTesting Waves 1-12) over the 182ab6fa feed:
`Muonroi.AspNetCore`, `Muonroi.SecurityTesting`,
`Muonroi.SecurityTesting.Abstractions`,
`Muonroi.SecurityTesting.Enterprise`,
`Muonroi.SecurityTesting.Extensions.Muonroi` (verify via the
`<repository commit=...>` in each `.nuspec`). The other 51 packages
remain at 182ab6fa. Re-running `scripts/build-local-feed.sh` at its
current pin would overwrite the five newer packages with 182ab6fa
builds — move the script pin to 1d19d1b2 (repacking all 56) before
the next feed rebuild. After repacking same-version packages, delete
their `~/.nuget/packages/<id>/3.1.0-dev` cache entries or restore
silently keeps the old binaries.

## How resolution stays honest

The repo-root `nuget.config` uses package source mapping:

- `Muonroi.*` → **only** `./local-feed`
- everything else → nuget.org

So a missing feed fails restore loudly (`NU1101`) instead of silently
falling back to the old 3.0.0 packages, and no other package can be
shadowed by the local folder.

## Docker / deploy

The Dockerfile copies `nuget.config` + `local-feed/` before
`dotnet restore` and fails the build with a clear message when the feed
is empty. **Run `scripts/build-local-feed.sh` before `docker build`** (or
in CI before the image build, with a core checkout available). The feed
is a build-time input only; the runtime image does not contain it.

## Retiring the feed

When Muonroi **3.1.0** is published to nuget.org:

1. Bump every `Muonroi.*` `PackageReference` from `3.1.0-dev` to `3.1.0`
   (Api + Tests csproj — they must all move together).
2. Delete `nuget.config`, `local-feed/`, and the two `scripts/` feed
   files, and remove the feed `COPY` block from the Dockerfile.
3. Restore/build/test, then update this document's pin note in the
   changelog of the release that does it.
