# Build context: overload/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Fraud/Fraud.csproj Fraud/
RUN dotnet restore Fraud/Fraud.csproj
COPY Common/ Common/
COPY Fraud/ Fraud/
RUN dotnet publish Fraud/Fraud.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Fraud.dll"]
