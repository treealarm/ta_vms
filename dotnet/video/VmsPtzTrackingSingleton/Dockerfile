FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/video/VmsPtzTrackingSingleton/VmsPtzTrackingSingleton.csproj", "dotnet/video/VmsPtzTrackingSingleton/"]
COPY ["dotnet/core/VmsLog/VmsLog.csproj", "dotnet/core/VmsLog/"]
COPY ["proto", "proto"]

RUN dotnet restore "dotnet/video/VmsPtzTrackingSingleton/VmsPtzTrackingSingleton.csproj"

COPY . .
WORKDIR "/src/dotnet/video/VmsPtzTrackingSingleton"
RUN dotnet publish "VmsPtzTrackingSingleton.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsPtzTrackingSingleton.dll"]
