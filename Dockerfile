# ── Frontend: build Studio (ES modules + @muonroi/ui-engine-* SDK vendor
#    files) into a wwwroot folder. No bundler; see frontend/scripts/build.mjs.
#    Requires @muonroi/ui-engine-contract/-client ^0.2.0 on npm.
FROM node:22-alpine AS frontend
WORKDIR /frontend
COPY frontend/package.json ./
RUN npm install --no-audit --no-fund
COPY frontend/ ./
RUN node scripts/build.mjs --out /wwwroot

# Build needs .NET 9 SDK: Muonroi.RuleEngine.SourceGenerators 3.0.0 targets Roslyn 4.13,
# which the .NET 8 SDK compiler (4.11) silently skips. App itself targets net8.0.
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY global.json ./
COPY backend/src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj backend/src/MuonroiRuleEngine.Api/
# Muonroi.* 3.1.0-dev is not on nuget.org yet: restore resolves it from the
# local feed (package source mapping in nuget.config). Build the feed
# BEFORE docker build: scripts/build-local-feed.sh (docs/LOCAL-NUGET-FEED.md).
COPY nuget.config ./
COPY local-feed/ local-feed/
RUN ls local-feed/*.nupkg >/dev/null 2>&1 || { echo "ERROR: local-feed is empty - run scripts/build-local-feed.sh before docker build"; exit 1; }
RUN dotnet restore backend/src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj
COPY backend/src/ backend/src/
COPY --from=frontend /wwwroot backend/src/MuonroiRuleEngine.Api/wwwroot
RUN dotnet publish backend/src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data && chown -R $APP_UID /data /app
USER $APP_UID
# Render Free profile: 512 MB RAM / 0.1 CPU. Workstation GC + heap hard limit
# keep the process comfortably inside the container memory budget.
ENV PORT=8080 \
    ConnectionStrings__AppDb="Data Source=/tmp/muonroi-rule-engine.db" \
    PdfConfigs__Policy__AllowModernLayout=true \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimit=0x10000000 \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
ENTRYPOINT ["dotnet", "MuonroiRuleEngine.Api.dll"]
