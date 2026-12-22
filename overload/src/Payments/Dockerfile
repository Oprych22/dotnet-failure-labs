# Build context: overload/src, so Common comes along.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Common/Common.csproj Common/
COPY Payments/Payments.csproj Payments/
RUN dotnet restore Payments/Payments.csproj
COPY Common/ Common/
COPY Payments/ Payments/
RUN dotnet publish Payments/Payments.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Payments.dll"]
