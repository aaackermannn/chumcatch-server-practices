# Build context: repository root (Server/ needs Packages/com.chumcatch.net from there).
# Two runtime targets, both on pinned .NET 10 images, published self-contained for linux-x64 so the VPS
# only runs the binaries (no SDK, no NuGet, no build on the 1-core machine).
#
#   docker build -f Server/deploy/Dockerfile --target realtime  -t chumcatch-realtime:pr7  .
#   docker build -f Server/deploy/Dockerfile --target directory -t chumcatch-directory:pr7 .
#
# The runtime images are Ubuntu 24.04 (noble) with only the .NET runtime dependencies. Both services run
# as the same unprivileged uid/gid 10001 and carry no shell user or home.

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0.400-noble
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:10.0.11-noble

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY Server/Directory.Build.props Server/
COPY Server/src/ Server/src/
COPY Packages/com.chumcatch.net/ Packages/com.chumcatch.net/
RUN dotnet publish Server/src/ChumCatch.Realtime/ChumCatch.Realtime.csproj \
      -c Release -r linux-x64 --self-contained true \
      -p:PublishSingleFile=true -p:InvariantGlobalization=true -p:DebugType=none \
      -o /out/realtime -v q \
 && dotnet publish Server/src/ChumCatch.Directory/ChumCatch.Directory.csproj \
      -c Release -r linux-x64 --self-contained true \
      -p:PublishSingleFile=true -p:InvariantGlobalization=true -p:DebugType=none \
      -o /out/directory -v q

FROM ${RUNTIME_IMAGE} AS base
RUN useradd --system --uid 10001 --user-group --no-create-home --shell /usr/sbin/nologin chumcatch
ENV DOTNET_GCHeapHardLimit=0x10000000 \
    DOTNET_EnableDiagnostics=0
USER 10001:10001

FROM base AS realtime
WORKDIR /app
COPY --from=build --chown=root:root /out/realtime/ /app/
EXPOSE 9000/udp
ENTRYPOINT ["/app/chumcatch-realtime"]

FROM base AS directory
WORKDIR /app
COPY --from=build --chown=root:root /out/directory/ /app/
EXPOSE 8080/tcp
ENTRYPOINT ["/app/chumcatch-directory"]
