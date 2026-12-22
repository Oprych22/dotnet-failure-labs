# Build context: outbox/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Sender/Sender.csproj Sender/
RUN dotnet restore Sender/Sender.csproj
COPY Common/ Common/
COPY Sender/ Sender/
RUN dotnet publish Sender/Sender.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Sender.dll"]
