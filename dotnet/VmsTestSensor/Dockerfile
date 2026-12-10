FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/VmsTestSensor/VmsTestSensor.csproj", "dotnet/VmsTestSensor/"]
COPY ["dotnet/VmsIntegration.Contracts/VmsIntegration.Contracts.csproj", "dotnet/VmsIntegration.Contracts/"]
COPY ["dotnet/VmsIntegration.Manifest/VmsIntegration.Manifest.csproj", "dotnet/VmsIntegration.Manifest/"]
COPY ["proto/vms_cfg.proto", "proto/"]
COPY ["proto/device_integration.proto", "proto/"]

RUN dotnet restore "dotnet/VmsTestSensor/VmsTestSensor.csproj"

COPY . .
WORKDIR "/src/dotnet/VmsTestSensor"
RUN dotnet publish "VmsTestSensor.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsTestSensor.dll"]
