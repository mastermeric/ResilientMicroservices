# syntax=docker/dockerfile:1
# One Dockerfile for all services. Build from the repository root:
#   docker build --build-arg SERVICE=OrderService -t order-service .

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG SERVICE
WORKDIR /src

# Restore first (cached layer until a csproj / package version changes)
COPY Directory.Build.props Directory.Packages.props ./
COPY BuildingBlocks/BuildingBlocks.csproj BuildingBlocks/
COPY ${SERVICE}/${SERVICE}.csproj ${SERVICE}/
RUN dotnet restore ${SERVICE}/${SERVICE}.csproj

COPY BuildingBlocks/ BuildingBlocks/
COPY ${SERVICE}/ ${SERVICE}/
RUN dotnet publish ${SERVICE}/${SERVICE}.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
ARG SERVICE
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    SERVICE_DLL=${SERVICE}.dll
COPY --from=build /app .
# Non-root (APP_UID is provided by the base image)
USER $APP_UID
EXPOSE 8080
# `exec` so dotnet is PID 1 and receives SIGTERM => graceful shutdown
ENTRYPOINT ["sh", "-c", "exec dotnet \"$SERVICE_DLL\""]
