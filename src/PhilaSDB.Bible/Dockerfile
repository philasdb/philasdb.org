# Native AOT build: the -aot SDK image adds the native toolchain (clang, zlib) that ILC links with.
# .NET 11 images are based on Ubuntu 26.04 (resolute); there are no noble images for 11.
#
# The Bible database and the embedding model are built ahead of time by the data builder
# (scripts/build-data.sh, or the data job in CI) and passed in as the "data" build context:
#   scripts/build-data.sh
#   docker build --build-context data=.data -t philasdb-bible .
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute-aot AS build
WORKDIR /src

COPY global.json Directory.Build.props philasdb.slnx ./
COPY src/PhilaSDB.ServiceDefaults/PhilaSDB.ServiceDefaults.csproj src/PhilaSDB.ServiceDefaults/
COPY src/PhilaSDB.Bible.Data/PhilaSDB.Bible.Data.fsproj src/PhilaSDB.Bible.Data/
COPY src/PhilaSDB.Bible/PhilaSDB.Bible.fsproj src/PhilaSDB.Bible/
RUN dotnet restore src/PhilaSDB.Bible/PhilaSDB.Bible.fsproj -r linux-x64

COPY src/PhilaSDB.ServiceDefaults/ src/PhilaSDB.ServiceDefaults/
COPY src/PhilaSDB.Bible.Data/ src/PhilaSDB.Bible.Data/
COPY src/PhilaSDB.Bible/ src/PhilaSDB.Bible/
RUN dotnet publish src/PhilaSDB.Bible/PhilaSDB.Bible.fsproj -c Release -r linux-x64 --no-restore -o /app/publish \
    && rm -f /app/publish/*.dbg /app/publish/*.pdb

# The app is a self-contained native executable, so it needs only the runtime dependencies
# (glibc, libstdc++ for ONNX Runtime, OpenSSL), not the .NET runtime
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.0-resolute-chiseled AS final
WORKDIR /app
COPY --from=build /app/publish .
# Read-only data: the app opens bible.db in place and loads the model from data/model (appsettings.json)
COPY --from=data bible.db data/bible.db
# The whole model directory: which files a model needs (vocabulary or SentencePiece model, external weights)
# depends on the model, and its model.json lists them
COPY --from=data model/ data/model/

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["./PhilaSDB.Bible"]
