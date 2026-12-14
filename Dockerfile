FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY backend/ByggepladsSafety.sln backend/
COPY backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj backend/src/ByggepladsSafety.Api/
RUN dotnet restore backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj

COPY backend/ backend/
RUN dotnet publish backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "ByggepladsSafety.Api.dll"]
