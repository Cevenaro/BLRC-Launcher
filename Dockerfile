# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:9.0-alpine AS build
WORKDIR /src

# Restore dependencies strictly for Protocol + Server (avoids Windows WPF SDK on Alpine Linux)
COPY Directory.Build.props ./
COPY src/BlrClientUpdate.Protocol/BlrClientUpdate.Protocol.csproj src/BlrClientUpdate.Protocol/
COPY src/BlrClientUpdate.Server/BlrClientUpdate.Server.csproj src/BlrClientUpdate.Server/
RUN dotnet restore src/BlrClientUpdate.Server/BlrClientUpdate.Server.csproj

# Copy source and publish Server
COPY src/BlrClientUpdate.Protocol/ src/BlrClientUpdate.Protocol/
COPY src/BlrClientUpdate.Server/ src/BlrClientUpdate.Server/
RUN dotnet publish src/BlrClientUpdate.Server/BlrClientUpdate.Server.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:9.0-alpine AS runtime
WORKDIR /app

# Prepare persistent data directory owned by non-root APP_UID (default 1654 in .NET 9 images)
RUN mkdir -p /data/blobs /data/releases /data/tmp \
    && chown -R "$APP_UID:$APP_UID" /data /app

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./

ENV DOTNET_RUNNING_IN_CONTAINER=true \
    ASPNETCORE_HTTP_PORTS="" \
    ASPNETCORE_URLS="" \
    BLR_CU_DATA_DIR=/data \
    BLR_CU_BIND_HOST=0.0.0.0 \
    BLR_CU_ADMIN_PORT=5020 \
    BLR_CU_PUBLIC_PORT=5120

EXPOSE 5020 5120

USER $APP_UID

ENTRYPOINT ["dotnet", "BlrClientUpdate.Server.dll"]
