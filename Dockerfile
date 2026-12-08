# Build from the repository root. Azure Container Apps requires linux/amd64:
#   docker build --platform linux/amd64 --target web -t radiomanager-web .
#   docker build --platform linux/amd64 --target cloud -t radiomanager-cloud .
# All base references are official MCR manifest-list digests, not mutable tags.
# Never pass runtime credentials as build arguments or copy private configuration.
FROM mcr.microsoft.com/dotnet/sdk:10.0.403-noble@sha256:212fe4cb74627d5adf9817a4088906ae3edff1bd853bb27565d4b46731efe61e AS source
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    NUGET_PACKAGES=/opt/nuget/packages
# Blazor's test-time static asset manifest references NuGet package paths. Keep
# that cache outside /root so the non-root qualification runner can read it.
WORKDIR /workspace
COPY global.json RadioManager.slnx ./
COPY src/ ./src/

FROM source AS web-publish
RUN dotnet restore src/RadioManager.Web/RadioManager.Web.csproj --locked-mode \
    && dotnet publish src/RadioManager.Web/RadioManager.Web.csproj \
       --configuration Release --no-restore --no-self-contained \
       -p:UseAppHost=false -p:ContinuousIntegrationBuild=true --output /out/web

FROM source AS cloud-publish
RUN dotnet restore src/RadioManager.Cloud/RadioManager.Cloud.csproj --locked-mode \
    && dotnet publish src/RadioManager.Cloud/RadioManager.Cloud.csproj \
       --configuration Release --no-restore --no-self-contained \
       -p:UseAppHost=false -p:ContinuousIntegrationBuild=true --output /out/cloud

# Tests run only on an explicitly owned disposable fixture, never during build.
# This SDK target is not a production image and is not copied into either final.
FROM source AS qualification-web
COPY tests/RadioManager.Web.Tests/ ./tests/RadioManager.Web.Tests/
RUN dotnet restore tests/RadioManager.Web.Tests/RadioManager.Web.Tests.csproj --locked-mode \
    && dotnet build tests/RadioManager.Web.Tests/RadioManager.Web.Tests.csproj --configuration Release --no-restore
ENV HOME=/tmp \
    DOTNET_CLI_HOME=/tmp \
    TMPDIR=/tmp
USER $APP_UID
ENTRYPOINT ["dotnet"]

FROM qualification-web AS qualification
USER root
# Also includes shared test sources linked by the Storage test project.
COPY tests/ ./tests/
RUN dotnet restore tests/RadioManager.Storage.Tests/RadioManager.Storage.Tests.csproj --locked-mode \
    && dotnet build tests/RadioManager.Storage.Tests/RadioManager.Storage.Tests.csproj --configuration Release --no-restore
USER $APP_UID

# VoicePreparation launches a real executable with a cleared environment and an
# absolute path. Install ffmpeg WITH its native codec dependencies. The immutable
# Ubuntu snapshot fixes the entire apt dependency graph; apt verifies signed
# repository metadata and package hashes. No floating Ubuntu mirrors are used.
FROM mcr.microsoft.com/dotnet/runtime:10.0.14-noble@sha256:4f1f30cf0bb4ab0c8b2daa84613051683456f8df4a9bf7c812e20d74962992ac AS cloud-runtime
USER root
RUN rm -f /etc/apt/sources.list /etc/apt/sources.list.d/* \
    && printf '%s\n' \
       'deb [signed-by=/usr/share/keyrings/ubuntu-archive-keyring.gpg check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/20261113T000000Z/ noble main universe' \
       'deb [signed-by=/usr/share/keyrings/ubuntu-archive-keyring.gpg check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/20261113T000000Z/ noble-updates main universe' \
       'deb [signed-by=/usr/share/keyrings/ubuntu-archive-keyring.gpg check-valid-until=no] https://snapshot.ubuntu.com/ubuntu/20261113T000000Z/ noble-security main universe' \
       > /etc/apt/sources.list.d/radiomanager-snapshot.list \
    && apt-get update \
    && apt-get install --yes --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*
ENV RADIOMANAGER_VOICE_FFMPEG=/usr/bin/ffmpeg \
    RadioManager__StorageMode=Azure \
    RadioManager__HostingMode=AzureContainerApps \
    DOTNET_ENVIRONMENT=Production
WORKDIR /app
USER $APP_UID

FROM cloud-runtime AS cloud
COPY --from=cloud-publish /out/cloud/ ./
ENTRYPOINT ["dotnet", "RadioManager.Cloud.dll"]
CMD ["work"]

# The HTTP host accepts ACA ingress only; Google, Storage managed identity and
# Telegram settings are injected at runtime. No connection-string/test fallback.
# Web admits durable work; it does not execute the speech adapter.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.14-noble@sha256:1a48394b6f29d3a32c79d9edecd4abda0ecbe8776d567dbfc4590ed6979c740c AS web
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    RadioManager__StorageMode=Azure \
    RadioManager__HostingMode=AzureContainerApps
WORKDIR /app
COPY --from=web-publish /out/web/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "RadioManager.Web.dll"]
