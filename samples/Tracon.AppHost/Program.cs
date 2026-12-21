// Starts the Tracon sample API on a pgvector-enabled PostgreSQL and opens the Aspire dashboard.
//
//   dotnet run --project samples/Tracon.AppHost
//
// The dashboard lists the API and the database. Its Traces page shows `tracon.run` and `chat` spans once an agent
// runs; its Metrics page lists the `Tracon` meter. Docker (or another container runtime Aspire supports) must be running.
//
// The model provider keys are NOT set here. Put them in the API's own user-secrets, as without the AppHost:
//   dotnet user-secrets set "Tracon:Providers:OpenAI:ApiKey" "sk-..." --project samples/Tracon.Api
//
// The API encrypts stored content, so with this database it needs its key once, or it stops at start:
//   dotnet user-secrets set "Tracon:ContentProtection:RawKeys:sample" "$(openssl rand -base64 32)" --project samples/Tracon.Api
//
// A local model needs no key. Name one to start an Ollama container next to the database (off by default):
//   dotnet run --project samples/Tracon.AppHost -- --Ollama:Model=qwen3:1.7b
// Then pull it once, while the AppHost runs; the model stays in the `tracon-ollama-models` volume:
//   docker exec tracon-ollama ollama pull qwen3:1.7b

var builder = DistributedApplication.CreateBuilder(args);

// 🚨 The image MUST carry the `vector` extension, because the sample API turns Knowledge on
// (`Tracon:PostgreSql:EnableKnowledge` in its appsettings.json) and the Knowledge migration runs
// `CREATE EXTENSION IF NOT EXISTS vector;`. Aspire's default PostgreSQL image does not ship it, and the API then stops at
// start with `extension "vector" is not available`. A host that leaves Knowledge off runs on the default image.
// `pg18` is the tag the integration tests and the capacity runs use.
var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector")
    .WithImageTag("pg18");

var database = postgres.AddDatabase("tracon");

// 🚨 Tracon reads `Tracon:PostgreSql:ConnectionString`; `WithReference` would write `ConnectionStrings__tracon`, which
// the API never reads. The environment variable below is the same key in the `__` form, and it wins over the user-secrets
// value the API may carry for a shared local database.
var api = builder.AddDotnetProject("tracon-api", "../Tracon.Api/Tracon.Api.csproj")
    .WithEnvironment("Tracon__PostgreSql__ConnectionString", database)
    .WaitFor(database);

// Opt-in local model. With no `Ollama:Model` the AppHost starts exactly the two resources above.
// The API registers its "ollama" provider from the two settings below, and runs the demo agents on it
// when it has no OpenAI key. The container name is fixed so the pull command above stays the same.
var ollamaModel = builder.Configuration["Ollama:Model"];

if (!string.IsNullOrWhiteSpace(ollamaModel))
{
    var ollama = builder.AddContainer("ollama", "ollama/ollama", "0.40.25")
        .WithContainerName("tracon-ollama")
        .WithVolume("tracon-ollama-models", "/root/.ollama")
        .WithHttpEndpoint(targetPort: 11434)
        .WithHttpHealthCheck("/");

    api.WithEnvironment(
            "Tracon__Providers__OpenAICompatible__ollama__Endpoint",
            ReferenceExpression.Create($"{ollama.GetEndpoint("http")}/v1"))
        .WithEnvironment("Tracon__Providers__OpenAICompatible__ollama__DefaultModel", ollamaModel)
        .WaitFor(ollama);
}

builder.Build().Run();
