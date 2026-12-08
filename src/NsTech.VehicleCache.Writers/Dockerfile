# Build context: repository root.  docker build -f src/NsTech.VehicleCache.Writers/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY Directory.Build.props global.json ./
COPY src/NsTech.VehicleCache.Writers/NsTech.VehicleCache.Writers.csproj src/NsTech.VehicleCache.Writers/
RUN dotnet restore src/NsTech.VehicleCache.Writers/NsTech.VehicleCache.Writers.csproj
COPY src/NsTech.VehicleCache.Writers/ src/NsTech.VehicleCache.Writers/
RUN dotnet publish src/NsTech.VehicleCache.Writers/NsTech.VehicleCache.Writers.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0.15
WORKDIR /app
COPY --from=build /app .
USER app
ENTRYPOINT ["dotnet", "NsTech.VehicleCache.Writers.dll"]
