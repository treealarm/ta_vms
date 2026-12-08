FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["dotnet/VmsBacnet/VmsBacnet.csproj", "dotnet/VmsBacnet/"]
COPY ["dotnet/VmsLog/VmsLog.csproj", "dotnet/VmsLog/"]

RUN dotnet restore "dotnet/VmsBacnet/VmsBacnet.csproj"

COPY . .
WORKDIR "/src/dotnet/VmsBacnet"
RUN dotnet publish "VmsBacnet.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "VmsBacnet.dll"]
