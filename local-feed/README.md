# Local NuGet feed (Muonroi 3.1.0-dev)

This folder is the local NuGet feed the repo-root `nuget.config` resolves
`Muonroi.*` packages from. The `.nupkg` files are **not committed** — build
them from the pinned core commit:

```bash
scripts/build-local-feed.sh          # core: ../muonroi-bb-core @ 182ab6fa
dotnet restore backend/MuonroiRuleEngine.sln
```

See `docs/LOCAL-NUGET-FEED.md` for the full story (why the placeholder
version exists, Docker/deploy notes, and how to retire the feed once
Muonroi 3.1.0 is published to nuget.org).
