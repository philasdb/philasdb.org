#:sdk Aspire.AppHost.Sdk@13.3.0
#:project ./src/PhilaSDB.Web/PhilaSDB.Web.fsproj
#:project ./src/PSDB.LiveStream/PSDB.LiveStream.fsproj
#:project ./src/PhilaSDB.Bible/PhilaSDB.Bible.fsproj

var builder = DistributedApplication.CreateBuilder(args);

var bible = builder.AddProject<Projects.PhilaSDB_Bible>("bible");

var livestream = builder.AddProject<Projects.PSDB_LiveStream>("livestream")
    .WithEnvironment("INTERNAL_WEBHOOK_SECRET", "dev-webhook-secret");

var web = builder.AddProject<Projects.PhilaSDB_Web>("web")
    .WithReference(bible)
    .WithReference(livestream)
    .WithEnvironment("INTERNAL_WEBHOOK_SECRET", "dev-webhook-secret")
    .WithEnvironment("BIBLE_BASE_URL", bible.GetEndpoint("http"))
    .WithEnvironment("LIVESTREAM_INTERNAL_URL", ReferenceExpression.Create($"{livestream.GetEndpoint("http")}/api/status"))
    .WithEnvironment("DEFAULT_HLS_URL", ReferenceExpression.Create($"{livestream.GetEndpoint("http")}/hls/live/demo/output.m3u8"));

livestream
    .WithReference(web)
    .WithEnvironment("WEBSITE_INTERNAL_URL", ReferenceExpression.Create($"{web.GetEndpoint("http")}/internal/livestream"))
    .WithEnvironment("PUBLIC_BASE_URL", livestream.GetEndpoint("http"))
    .WithEnvironment("ALLOWED_ORIGINS", web.GetEndpoint("http"));

builder.Build().Run();
