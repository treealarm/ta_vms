FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/integrations/Company.Integration/Company.Integration.csproj", "dotnet/integrations/Company.Integration/"]
COPY ["dotnet/integrations/VmsIntegration.Contracts/VmsIntegration.Contracts.csproj", "dotnet/integrations/VmsIntegration.Contracts/"]
COPY ["dotnet/integrations/VmsIntegration.Manifest/VmsIntegration.Manifest.csproj", "dotnet/integrations/VmsIntegration.Manifest/"]
COPY ["proto/vms_cfg.proto", "proto/"]
COPY ["proto/device_integration.proto", "proto/"]

RUN dotnet restore "dotnet/integrations/Company.Integration/Company.Integration.csproj"

COPY . .
WORKDIR "/src/dotnet/integrations/Company.Integration"
RUN dotnet publish "Company.Integration.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "Company.Integration.dll"]
