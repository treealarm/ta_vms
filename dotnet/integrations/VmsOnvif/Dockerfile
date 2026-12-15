FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/integrations/VmsOnvif/VmsOnvif.csproj", "dotnet/integrations/VmsOnvif/"]
COPY ["dotnet/web/web_srv.Types/web_srv.Types.csproj", "dotnet/web/web_srv.Types/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/integrations/VmsOnvif/VmsOnvif.csproj"

COPY . .
WORKDIR "/src/dotnet/integrations/VmsOnvif"
RUN dotnet publish "VmsOnvif.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsOnvif.dll"]
