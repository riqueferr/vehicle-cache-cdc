# Build context: repository root.  docker build -f src/NsTech.VehicleCache.Worker/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY Directory.Build.props global.json ./
COPY src/NsTech.VehicleCache.Worker/NsTech.VehicleCache.Worker.csproj src/NsTech.VehicleCache.Worker/
RUN dotnet restore src/NsTech.VehicleCache.Worker/NsTech.VehicleCache.Worker.csproj
COPY src/NsTech.VehicleCache.Worker/ src/NsTech.VehicleCache.Worker/
RUN dotnet publish src/NsTech.VehicleCache.Worker/NsTech.VehicleCache.Worker.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0.15
WORKDIR /app
COPY --from=build /app .
USER app
ENTRYPOINT ["dotnet", "NsTech.VehicleCache.Worker.dll"]
