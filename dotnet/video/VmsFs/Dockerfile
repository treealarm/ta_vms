FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/video/VmsFs/VmsFs.csproj", "dotnet/video/VmsFs/"]
COPY ["dotnet/core/VmsDb/VmsDb.csproj", "dotnet/core/VmsDb/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["dotnet/web/web_srv.Types/web_srv.Types.csproj", "dotnet/web/web_srv.Types/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/video/VmsFs/VmsFs.csproj"

COPY . .
WORKDIR "/src/dotnet/video/VmsFs"
RUN dotnet publish "VmsFs.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsFs.dll"]
