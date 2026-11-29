# The push gateway the app publisher runs (docs/push-gateway.md). It references nothing else in the
# solution and needs no RaindropProto checkout. Built from the repository root as context, so it picks
# up Directory.Build.props (warnings are errors) and the root .dockerignore:
#   docker build -f PushGateway/Dockerfile -t raindrop-push-gateway .
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src/RaindropServer
# Project files first, so the restore layer stays cached until a dependency changes.
COPY ["Directory.Build.props", "./"]
COPY ["PushGateway/PushGateway.csproj", "PushGateway/"]
RUN dotnet restore "PushGateway/PushGateway.csproj"
COPY PushGateway/ PushGateway/
RUN dotnet publish "PushGateway/PushGateway.csproj" -c $BUILD_CONFIGURATION --no-restore -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .

# Plain HTTP inside the container: TLS ends at the publisher's proxy or load balancer in front.
# The gateway keeps no state. Mount the APNs .p8 key and the FCM service-account file read-only, e.g.
#   -v /srv/gateway/keys:/app/keys:ro
#   -e RAINDROP_GATEWAY_SECRET=... (openssl rand -base64 32; the same value on every replica, forever)
#   -e RAINDROP_GATEWAY_APNS_KEY_PATH=/app/keys/AuthKey_XXXXXXXXXX.p8
#   -e RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH=/app/keys/service-account.json
ENV RAINDROP_GATEWAY_URLS=http://0.0.0.0:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "PushGateway.dll"]
