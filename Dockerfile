# Build needs .NET 9 SDK: Muonroi.RuleEngine.SourceGenerators 3.0.0 targets Roslyn 4.13,
# which the .NET 8 SDK compiler (4.11) silently skips. App itself targets net8.0.
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj src/MuonroiRuleEngine.Api/
RUN dotnet restore src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj
COPY src/ src/
RUN dotnet publish src/MuonroiRuleEngine.Api/MuonroiRuleEngine.Api.csproj -c Release -o /app --no-restore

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
