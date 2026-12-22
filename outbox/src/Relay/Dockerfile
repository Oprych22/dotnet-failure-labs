# Build context: outbox/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Relay/Relay.csproj Relay/
RUN dotnet restore Relay/Relay.csproj
COPY Common/ Common/
COPY Relay/ Relay/
RUN dotnet publish Relay/Relay.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Relay.dll"]
