FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/integrations/VmsTestSensor/VmsTestSensor.csproj", "dotnet/integrations/VmsTestSensor/"]
COPY ["dotnet/integrations/VmsIntegration.Contracts/VmsIntegration.Contracts.csproj", "dotnet/integrations/VmsIntegration.Contracts/"]
COPY ["dotnet/integrations/VmsIntegration.Manifest/VmsIntegration.Manifest.csproj", "dotnet/integrations/VmsIntegration.Manifest/"]
COPY ["proto/vms_cfg.proto", "proto/"]
COPY ["proto/device_integration.proto", "proto/"]

RUN dotnet restore "dotnet/integrations/VmsTestSensor/VmsTestSensor.csproj"

COPY . .
WORKDIR "/src/dotnet/integrations/VmsTestSensor"
RUN dotnet publish "VmsTestSensor.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsTestSensor.dll"]
