FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/BzLink.Protocol/BzLink.Protocol.csproj src/BzLink.Protocol/
COPY src/BzLink.Broker/BzLink.Broker.csproj src/BzLink.Broker/
RUN dotnet restore src/BzLink.Broker/BzLink.Broker.csproj
COPY src/BzLink.Protocol/ src/BzLink.Protocol/
COPY src/BzLink.Broker/ src/BzLink.Broker/
RUN dotnet publish src/BzLink.Broker/BzLink.Broker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "BzLink.Broker.dll"]
