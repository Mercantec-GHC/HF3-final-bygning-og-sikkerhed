FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj ./
RUN dotnet restore
COPY src/ByggepladsSafety.Api/ ./
RUN dotnet publish --no-restore -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/ ./
COPY scripts/incident-append-only.sql ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "ByggepladsSafety.Api.dll"]
