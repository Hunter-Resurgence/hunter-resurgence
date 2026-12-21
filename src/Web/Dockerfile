# syntax=docker/dockerfile:1
# Build context: the repository root (docker build -f src/Web/Dockerfile .), for global.json, the licence notices (the app ships THIRD-PARTY-NOTICES.md), src/Ui and src/Services.
# the SDK of global.json, as in CI and for the committed lock files: bump all three together
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY global.json THIRD-PARTY-NOTICES.md ./
# all sources before the restore: the SDK adds an implicit package reference only when it sees the project's .razor files
COPY src ./src
# portable (no runtime identifier), so the committed lock files apply as they are
RUN dotnet restore src/Web/Resurgence.Web.csproj --locked-mode
RUN dotnet publish src/Web/Resurgence.Web.csproj -c Release --no-restore -o /out

# the runtime that SDK ships (10.0.405 = 10.0.16); the standard image listens on 8080 (ASPNETCORE_HTTP_PORTS) and has the non-root user $APP_UID
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
# the pages upper-case and format dates in the visitor's culture: fail the build if ICU is missing
RUN ls /usr/lib/*/libicuuc.so.* > /dev/null
WORKDIR /app
COPY --from=build /out ./
# the cookie-signing keys: a volume in deploy/compose.yml; a new named volume takes this folder's owner, so the app can write it
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys && chown -R $APP_UID /home/app/.aspnet
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Resurgence.Web.dll"]
