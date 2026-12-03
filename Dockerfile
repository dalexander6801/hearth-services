# The Hearth API. Build from the repository root:
#   docker build -t hearth-services .
# Builds natively on the Pi (linux/arm64) as well as on x64.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, so package downloads are cached between builds.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Hearth.Domain/Hearth.Domain.csproj src/Hearth.Domain/
COPY src/Hearth.Application/Hearth.Application.csproj src/Hearth.Application/
COPY src/Hearth.Infrastructure/Hearth.Infrastructure.csproj src/Hearth.Infrastructure/
COPY src/Hearth.Api/Hearth.Api.csproj src/Hearth.Api/
RUN dotnet restore src/Hearth.Api/Hearth.Api.csproj

# The analyzer settings: without them the build applies stricter defaults than CI and fails.
COPY .editorconfig ./
COPY src/ src/
RUN dotnet publish src/Hearth.Api/Hearth.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Loopback only: the API has no authentication, so it must never listen on the network by default.
# deploy/docker-compose.yml runs it with host networking on http://127.0.0.1:5210, behind the UI's
# nginx. To listen anywhere else, set ASPNETCORE_URLS deliberately when running the container.
ENV ASPNETCORE_URLS=http://127.0.0.1:5210
USER app
ENTRYPOINT ["dotnet", "Hearth.Api.dll"]
