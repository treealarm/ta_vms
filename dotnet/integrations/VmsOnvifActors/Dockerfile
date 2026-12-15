FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/integrations/VmsOnvifActors/VmsOnvifActors.csproj", "dotnet/integrations/VmsOnvifActors/"]
COPY ["dotnet/web/web_srv.Types/web_srv.Types.csproj", "dotnet/web/web_srv.Types/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]

RUN dotnet restore "dotnet/integrations/VmsOnvifActors/VmsOnvifActors.csproj"

COPY . .
WORKDIR "/src/dotnet/integrations/VmsOnvifActors"
RUN dotnet publish "VmsOnvifActors.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsOnvifActors.dll"]
