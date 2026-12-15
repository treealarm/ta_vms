FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["tests/device-integration/DeviceBench/DeviceBench.csproj", "tests/device-integration/DeviceBench/"]
COPY ["dotnet/integrations/VmsIntegration.Contracts/VmsIntegration.Contracts.csproj", "dotnet/integrations/VmsIntegration.Contracts/"]
COPY ["dotnet/integrations/VmsIntegration.Manifest/VmsIntegration.Manifest.csproj", "dotnet/integrations/VmsIntegration.Manifest/"]
COPY ["proto/vms_cfg.proto", "proto/"]
COPY ["proto/device_integration.proto", "proto/"]
COPY ["proto/vms_map.proto", "proto/"]

RUN dotnet restore "tests/device-integration/DeviceBench/DeviceBench.csproj"

COPY . .
WORKDIR "/src/tests/device-integration/DeviceBench"
RUN dotnet publish "DeviceBench.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "DeviceBench.dll"]
