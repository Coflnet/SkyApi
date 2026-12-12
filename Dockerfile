FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
# Keep MSBuild nodes, the MSBuild server and VBCSCompiler from outliving a RUN step,
# so their /tmp/MSBuild* pipe files cannot vanish while BuildKit snapshots the layer.
ENV MSBUILDDISABLENODEREUSE=1 \
    DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
    UseSharedCompilation=false
WORKDIR /build
ARG CACHEBUST=16
RUN git init dev && git -C dev remote add origin https://github.com/Coflnet/HypixelSkyblock.git && git -C dev fetch --depth=1 origin 8c569be7c88caa823d519beec50535dd997a88a9 && git -C dev checkout --detach FETCH_HEAD \
    && git clone --depth=1 https://github.com/Coflnet/SkyBackendForFrontend.git \
    && git clone --depth=1 https://github.com/Coflnet/SkyFilter.git
ARG SHARED_GOALS_REVISION=499908b96f7da2b10bde2f231ba9f5d7fb789b12
RUN git -C /build/SkyBackendForFrontend fetch --depth=1 origin "$SHARED_GOALS_REVISION" \
    && git -C /build/SkyBackendForFrontend checkout --detach FETCH_HEAD
WORKDIR /build/sky
RUN git clone --depth=1 https://github.com/Ekwav/NotEnoughUpdates-REPO.git NEU-REPO \
    && rm -rf NEU-REPO/.git NEU-REPO/items
COPY SkyApi.csproj SkyApi.csproj
RUN dotnet restore
COPY . .

FROM build AS test
RUN rm SkyApi.sln && dotnet test

FROM test AS publish
RUN dotnet publish -c release -o /app /p:UseAppHost=false /p:PublishReadyToRun=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
# The chiseled image still ships glibc 2.39-0ubuntu8.12 and has no package manager.
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends apt libapt-pkg6.0t64 libc6 libc-bin \
    && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' libc6)" ge 2.39-0ubuntu8.13 \
    && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' libc-bin)" ge 2.39-0ubuntu8.13 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=publish --chown=$APP_UID:$APP_UID /app .
COPY --from=publish --chown=$APP_UID:$APP_UID /build/sky/NEU-REPO NEU-REPO

ENV ASPNETCORE_URLS=http://+:8000 \
    DOTNET_EnableDiagnostics=0 \
    COMPlus_EnableDiagnostics=0 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    HOME=/tmp \
    TMPDIR=/tmp

USER $APP_UID

ENTRYPOINT ["dotnet", "SkyApi.dll", "--hostBuilder:reloadConfigOnChange=false"]
