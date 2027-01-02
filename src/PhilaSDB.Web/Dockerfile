FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute-aot AS build
WORKDIR /src

COPY global.json Directory.Build.props ./
COPY src/PhilaSDB.ServiceDefaults/PhilaSDB.ServiceDefaults.csproj src/PhilaSDB.ServiceDefaults/
COPY src/PhilaSDB.Web/PhilaSDB.Web.fsproj src/PhilaSDB.Web/
RUN dotnet restore src/PhilaSDB.Web/PhilaSDB.Web.fsproj -r linux-x64

COPY src/PhilaSDB.ServiceDefaults/ src/PhilaSDB.ServiceDefaults/
COPY src/PhilaSDB.Web/ src/PhilaSDB.Web/
RUN dotnet publish src/PhilaSDB.Web/PhilaSDB.Web.fsproj -c Release -r linux-x64 --no-restore -o /app/publish \
    && rm -f /app/publish/*.dbg /app/publish/*.pdb

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.0-resolute-chiseled AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["./PhilaSDB.Web"]
