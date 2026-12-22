# Build context: outbox/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Bank/Bank.csproj Bank/
RUN dotnet restore Bank/Bank.csproj
COPY Common/ Common/
COPY Bank/ Bank/
RUN dotnet publish Bank/Bank.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Bank.dll"]
