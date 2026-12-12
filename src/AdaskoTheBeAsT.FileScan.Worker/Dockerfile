# escape=`
# Build from the repository root (Windows Docker engine):
#   docker build -f src/AdaskoTheBeAsT.FileScan.Worker/Dockerfile -t adaskothebeast/filescan-worker .
#   docker build -f src/AdaskoTheBeAsT.FileScan.Worker/Dockerfile --build-arg SCAN_WORKER_PROVIDERS=azure --build-arg SCAN_ENGINES=yarax,clamav -t adaskothebeast/filescan-worker:azure .
ARG BASE_IMAGE=adaskothebeast/nanoserver:aspnet-x64-11.0.0-ltsc2025-v3.0.0
ARG SCAN_WORKER_PROVIDERS=all
ARG SCAN_ENGINES=all
FROM mcr.microsoft.com/dotnet/sdk:11.0-windowsservercore-ltsc2025 AS build
ARG SCAN_WORKER_PROVIDERS
ARG SCAN_ENGINES

SHELL ["cmd", "/S", "/C"]
WORKDIR C:\src

COPY Directory.Build.props Directory.Packages.props Directory.Build.targets DeterministicBuild.targets stylecop.json SecurityCodeScan.config.yml .editorconfig global.json ./
COPY src/ src/

RUN dotnet restore src/AdaskoTheBeAsT.FileScan.Worker/AdaskoTheBeAsT.FileScan.Worker.csproj `
    -r win-x64 `
    -p:ScanWorkerProviders=%SCAN_WORKER_PROVIDERS% `
    -p:ScanEngines=%SCAN_ENGINES% `
    -p:UseLocalClamAvProjects=false -p:UseLocalMessagingProjects=false -p:UseLocalStorageProjects=false -p:UseLocalYaraXProjects=false

RUN dotnet publish src/AdaskoTheBeAsT.FileScan.Worker/AdaskoTheBeAsT.FileScan.Worker.csproj `
    -c Release `
    -r win-x64 `
    --no-restore `
    --self-contained false `
    -p:UseAppHost=false `
    -p:ScanWorkerProviders=%SCAN_WORKER_PROVIDERS% `
    -p:ScanEngines=%SCAN_ENGINES% `
    -p:UseLocalClamAvProjects=false -p:UseLocalMessagingProjects=false -p:UseLocalStorageProjects=false -p:UseLocalYaraXProjects=false `
    -o C:\out

FROM ${BASE_IMAGE}

SHELL ["cmd", "/S", "/C"]
USER ContainerAdministrator
WORKDIR C:\app

COPY --from=build ["C:/out/", "C:/app/"]

RUN if not exist C:\app\rules mkdir C:\app\rules `
    && if not exist C:\app\temp mkdir C:\app\temp `
    && icacls C:\app\rules /grant *S-1-5-32-545:(OI)(CI)M /T >nul `
    && icacls C:\app\temp /grant *S-1-5-32-545:(OI)(CI)M /T >nul

USER ContainerUser

ENV ASPNETCORE_URLS=http://+:8080 `
    YaraXConfiguration__TempDirectory=C:\app\temp `
    FileScanSpool__TempDirectory=C:\app\temp
EXPOSE 8080

ENTRYPOINT ["dotnet", "AdaskoTheBeAsT.FileScan.Worker.dll"]
