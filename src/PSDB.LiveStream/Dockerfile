# NativeAOT build: the app compiles to a single native executable, so the runtime image only needs the
# OS dependencies (runtime-deps), not the .NET runtime.
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled AS base
WORKDIR /app
EXPOSE 10000
EXPOSE 1935

# The "-aot" SDK image includes the native toolchain (clang, zlib) NativeAOT links with.
FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/PhilaSDB.ServiceDefaults/PhilaSDB.ServiceDefaults.csproj src/PhilaSDB.ServiceDefaults/
COPY src/PSDB.LiveStream/PSDB.LiveStream.fsproj src/PSDB.LiveStream/
RUN dotnet restore src/PSDB.LiveStream -r linux-x64
COPY src/PhilaSDB.ServiceDefaults/ src/PhilaSDB.ServiceDefaults/
COPY src/PSDB.LiveStream/ src/PSDB.LiveStream/
RUN dotnet publish src/PSDB.LiveStream -r linux-x64 -c Release --no-restore -o /app/publish \
    && rm -f /app/publish/*.dbg \
    && mkdir -p /app/publish/hls-output

FROM base AS final
# Chiseled images run as the non-root "app" user (UID 1654), which needs to write HLS segments.
COPY --from=build --chown=1654:1654 /app/publish .
ENTRYPOINT ["./PSDB.LiveStream"]
