# syntax=docker/dockerfile:1
# Build context: the repository root (docker build -f server/Server/Dockerfile .), for global.json and the licence notices (the app ships THIRD-PARTY-NOTICES.md).
# Same SDK and runtime tags as src/Web/Dockerfile: bump all of them together (docs/deploy.md).
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY global.json THIRD-PARTY-NOTICES.md ./
COPY server/Server ./server/Server
COPY server/facts ./server/facts
COPY src/Restore ./src/Restore
COPY src/Shared ./src/Shared
# portable (no runtime identifier), so the committed lock file applies as it is
RUN dotnet restore server/Server/Server.csproj --locked-mode
RUN dotnet publish server/Server/Server.csproj -c Release --no-restore -o /out
# the portable publish holds the native libraries (SkiaSharp, SQLite) of every platform; the image is glibc and loads only the folder of the architecture it is built for (linux/amd64 and linux/arm64; any other fails the build, not the start)
ARG TARGETARCH
RUN case "${TARGETARCH:-amd64}" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "unsupported architecture ${TARGETARCH}" >&2; exit 1 ;; esac \
 && find /out/runtimes -mindepth 1 -maxdepth 1 ! -name "$rid" -exec rm -rf {} +

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
WORKDIR /app
COPY --from=build /out ./
# the licence notices of the picture library's native binary (THIRD-PARTY-NOTICES.md says they ship): the build fails without them
RUN test -s licences/SkiaSharp-LICENSE.txt && grep -q libwebp licences/SkiaSharp-THIRD-PARTY-NOTICES.txt && grep -q FreeType licences/SkiaSharp-THIRD-PARTY-NOTICES.txt && test -s THIRD-PARTY-NOTICES.md
# data_dir of settings.json is /data and the backup sidecar writes /backups: volumes in deploy/compose.yml; a new named volume takes this folder's owner, so the app can write it
RUN mkdir /data /backups && chown $APP_UID /data /backups
# the settings file is mounted here (SERVER_SETTINGS); its relative paths are relative to it. Plain HTTP listener on 8080, the proxy's side
ENV SERVER_SETTINGS=/srv/settings.json
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "server.dll"]
