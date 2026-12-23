FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/video/VmsAnalytics/VmsAnalytics.csproj", "dotnet/video/VmsAnalytics/"]
COPY ["dotnet/core/VmsDb/VmsDb.csproj", "dotnet/core/VmsDb/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/video/VmsAnalytics/VmsAnalytics.csproj"

COPY . .
WORKDIR "/src/dotnet/video/VmsAnalytics"
RUN dotnet publish "VmsAnalytics.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsAnalytics.dll"]
