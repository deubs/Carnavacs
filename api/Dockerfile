# C# API on Linux. Optional: the production API runs on the Windows servers (.100 / .101).
# Build from the repository root:  docker compose --profile api build api
# Configuration is never baked into the image: mount appsettings.json read-only at run time
# (see compose.yaml) or pass settings as environment variables (Jwt__Key, ConnectionStrings__Carnaval, ...).

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Carnavacs.Api.csproj ./
RUN dotnet restore Carnavacs.Api.csproj
COPY . ./
RUN dotnet publish Carnavacs.Api.csproj -c Release -o /out --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
# appsettings.json.sample writes its file log to /logs; the image's non-root user owns it.
RUN mkdir /logs && chown "$APP_UID" /logs
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# No HEALTHCHECK: the runtime image has no HTTP client. The dashboard already polls /api/health.
ENTRYPOINT ["dotnet", "Carnavacs.Api.dll"]
