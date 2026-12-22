# Build context: auth/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Ledger/Ledger.csproj Ledger/
RUN dotnet restore Ledger/Ledger.csproj
COPY Common/ Common/
COPY Ledger/ Ledger/
RUN dotnet publish Ledger/Ledger.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Ledger.dll"]
