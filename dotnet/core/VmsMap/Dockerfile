FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/core/VmsMap/VmsMap.csproj", "dotnet/core/VmsMap/"]
COPY ["dotnet/core/VmsDb/VmsDb.csproj", "dotnet/core/VmsDb/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/core/VmsMap/VmsMap.csproj"

COPY . .
WORKDIR "/src/dotnet/core/VmsMap"
RUN dotnet publish "VmsMap.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsMap.dll"]
