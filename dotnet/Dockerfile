# The build context is the repo root, because the scripts in database/ are embedded.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
WORKDIR /src/dotnet
RUN dotnet publish Rejoin -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Kestrel is set up in code, so the image's default port is cleared.
ENV ListenOnAllAddresses=true ASPNETCORE_HTTP_PORTS=
USER $APP_UID
EXPOSE 5080
ENTRYPOINT ["dotnet", "Rejoin.dll"]
