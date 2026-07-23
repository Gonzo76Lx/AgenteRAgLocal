using AgenteRAGLocal.Infrastructure.Data;
using AgenteRAGLocal.Infrastructure.Services;
using AgenteRAGLocal.Application.Interfaces;
using AgenteRAGLocal.Application.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;
using Qdrant.Client;
using Microsoft.SemanticKernel.Connectors.Ollama;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

// Ensure the application uses the configured port from launchSettings.json or appsettings.json
var url = builder.Configuration["ASPNETCORE_URLS"] ?? "http://localhost:5005";
builder.WebHost.UseUrls(url);

// Configurações via appsettings.json
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
var redisConfig = builder.Configuration.GetSection("ExternalServices:Redis");
var ollamaConfig = builder.Configuration.GetSection("ExternalServices:Ollama");
var qdrantConfig = builder.Configuration.GetSection("ExternalServices:Qdrant");

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// SQL Server
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

// In-Memory & Redis Caching
builder.Services.AddMemoryCache();
try
{
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        options.Configuration = redisConfig["Configuration"];
        options.InstanceName = redisConfig["InstanceName"];
    });
}
catch { /* Fallback to MemoryCache if Redis unavailable */ }

// Semantic Kernel
var ollamaEndpoint = new Uri(ollamaConfig["Endpoint"] ?? "http://localhost:11434");
var ollamaTimeoutSeconds = int.TryParse(ollamaConfig["RequestTimeoutSeconds"], out var timeoutValue) ? timeoutValue : 300;
var ollamaHttpClient = new HttpClient
{
    BaseAddress = ollamaEndpoint,
    Timeout = TimeSpan.FromSeconds(ollamaTimeoutSeconds)
};

var kernelBuilder = Kernel.CreateBuilder();
kernelBuilder.Services.AddOllamaChatCompletion(modelId: ollamaConfig["ChatModel"] ?? "llama3.2:3b", httpClient: ollamaHttpClient);
kernelBuilder.AddOllamaEmbeddingGenerator(modelId: ollamaConfig["EmbeddingModel"] ?? "paraphrase-multilingual:latest", httpClient: ollamaHttpClient);
builder.Services.AddTransient(sp => kernelBuilder.Build());

// Qdrant
builder.Services.AddSingleton(new QdrantClient(qdrantConfig["Host"] ?? "localhost", port: int.Parse(qdrantConfig["Port"] ?? "6334")));

// Custom Services
builder.Services.AddScoped<DocumentProcessor>();
builder.Services.AddScoped<IRagService, RagService>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowAll");
app.UseAuthorization();
app.MapControllers();

app.Run();
