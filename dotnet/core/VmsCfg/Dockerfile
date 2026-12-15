FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/core/VmsCfg/VmsCfg.csproj", "dotnet/core/VmsCfg/"]
COPY ["dotnet/web/web_srv.Types/web_srv.Types.csproj", "dotnet/web/web_srv.Types/"]
COPY ["dotnet/core/VmsDb/VmsDb.csproj", "dotnet/core/VmsDb/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["dotnet/integrations/VmsIntegration.Manifest/VmsIntegration.Manifest.csproj", "dotnet/integrations/VmsIntegration.Manifest/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/core/VmsCfg/VmsCfg.csproj"

COPY . .
WORKDIR "/src/dotnet/core/VmsCfg"
RUN dotnet publish "VmsCfg.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsCfg.dll"]
