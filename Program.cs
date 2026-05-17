using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Azure.Cosmos;
using Azure.AI.OpenAI;
using Azure;
using System;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.AspNetCore.Mvc;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Plato18Api.Configs; // Add this
using System.Security.Cryptography.X509Certificates;



var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = "https://accounts.google.com";
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = "https://accounts.google.com",
            ValidateAudience = true,
            ValidAudience = "356633912313-ic5jtfhoe6ga54v8j5r74iue05s0avun.apps.googleusercontent.com",
            ValidateLifetime = true
        };
    });

builder.Services.AddAuthorization();

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();


builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowSpecificOrigins", policy =>
    {
        policy.WithOrigins("http://localhost:3000", "https://platostaticstorage.z13.web.core.windows.net") // Your React app's origin
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

// Set up Key Vault
var keyVaultUrl = "https://kv-plato-ai.vault.azure.net/";
builder.Configuration.AddAzureKeyVault(new Uri(keyVaultUrl), new DefaultAzureCredential());

var openAiUrl = "https://openai-plato.openai.azure.com";

// Get Secrets
var blobConnectionString = builder.Configuration["BlobStorageConnectionString"];
var cosmosConnectionString = builder.Configuration["CosmosDbConnectionString"];
var azureOpenAiKey = builder.Configuration["AzureOpenAIKey"];
var ttsKey = builder.Configuration["TtsKey"];
var openAiKey = builder.Configuration["OpenAIKey"];
var googleSearchKey = builder.Configuration["GoogleSearchKey"];
var googleVideoKey = builder.Configuration["GoogleVideoKey"];
var dallEKey = builder.Configuration["DallEKey"];
var falAiKey = builder.Configuration["FalAiKey"];
var elevenLabsKey = builder.Configuration["ElevenLabsKey"];
var supermemoryApiKey = builder.Configuration["SupermemoryApiKey"] ?? "";

// Register Clients as Singletons
builder.Services.AddSingleton(new BlobServiceClient(blobConnectionString));
builder.Services.AddSingleton(new CosmosClient(cosmosConnectionString));
builder.Services.AddSingleton(new OpenAIClient(new Uri(openAiUrl), new AzureKeyCredential(azureOpenAiKey)));

// Register TtsConfig as a Singleton
builder.Services.AddSingleton(new SecretsConfig(ttsKey, openAiKey, azureOpenAiKey, googleSearchKey, googleVideoKey, dallEKey, falAiKey, elevenLabsKey, supermemoryApiKey));

// builder.WebHost.ConfigureKestrel(serverOptions =>
// {
//     serverOptions.ConfigureHttpsDefaults(httpsOptions =>
//     {
//         httpsOptions.ServerCertificate = new X509Certificate2(
//             "/etc/letsencrypt/live/plato-vm.westus.cloudapp.azure.com/fullchain.pem",
//             "/etc/letsencrypt/live/plato-vm.westus.cloudapp.azure.com/privkey.pem"
//         );
//     });
// });

// // Load PFX Certificate
// uncomment 90-102 for deployment.
// string pfxPath = "/home/girinath19/certs/certificate.pfx";
// string pfxPassword = "Girinath1!"; // Use environment variables for security

// builder.WebHost.ConfigureKestrel(serverOptions =>
// {
//     serverOptions.ListenAnyIP(5001, listenOptions =>
//     {
//         var cert = new X509Certificate2(pfxPath, pfxPassword,
//             X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
//         listenOptions.UseHttps(cert);
//     });
// });
var app = builder.Build();
//add https for deployment
app.Urls.Add("http://0.0.0.0:5001"); // Listen on all interfaces on port 5000

app.UseCors("AllowSpecificOrigins");
app.UseAuthentication();
app.UseAuthorization();
// Configure the HTTP request pipeline.
app.UseSwagger();
app.UseSwaggerUI();
app.Use(async (context, next) =>
{
    context.Response.Headers.Add("Cross-Origin-Opener-Policy", "unsafe-none");
    await next();
});

app.UseHttpsRedirection();

app.MapControllers();

app.Run();
