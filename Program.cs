using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using ApiNexusPC.Models;
using ApiNexusPC.Services;

var builder = WebApplication.CreateBuilder(args);

// Configuración de puerto para Render / Docker
var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// 1. Configuración de CORS
var defaultOrigins = string.Join(',', new[] {
    "http://localhost:5173", "http://127.0.0.1:5173",
    "http://localhost:3000", "http://localhost:5500", "http://127.0.0.1:5500",
    "https://nexus-pc-65227.web.app", "https://nexus-pc-65227.firebaseapp.com"
});
var allowedOriginsEnv = Environment.GetEnvironmentVariable("ALLOWED_ORIGINS");

builder.Services.AddCors(options =>
{
    options.AddPolicy("frontend", policy =>
    {
        if (!string.IsNullOrWhiteSpace(allowedOriginsEnv) && allowedOriginsEnv != "*")
        {
            var origins = allowedOriginsEnv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
        }
        else
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
    });
});

// 2. Configuración de Google Cloud Firestore
var projectId = Environment.GetEnvironmentVariable("FIREBASE_PROJECT_ID")
    ?? builder.Configuration["Firebase:ProjectId"]
    ?? "nexus-pc-65227";

builder.Services.AddSingleton(_ =>
{
    // A. En producción (Render / Cloud Run) mediante el JSON completo en la variable de entorno
    var serviceAccountJson = Environment.GetEnvironmentVariable("FIREBASE_SERVICE_ACCOUNT_JSON");
    if (!string.IsNullOrWhiteSpace(serviceAccountJson))
    {
        var credential = GoogleCredential.FromJson(serviceAccountJson);
        return new FirestoreDbBuilder
        {
            ProjectId = projectId,
            Credential = credential
        }.Build();
    }

    // B. En desarrollo local con GOOGLE_APPLICATION_CREDENTIALS o en la ruta de descargas
    var credentialPath = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")
        ?? @"C:\Users\leona\Downloads\firebase\nexuspc-service-account.json";

    if (File.Exists(credentialPath))
    {
        var credential = GoogleCredential.FromFile(credentialPath);
        return new FirestoreDbBuilder
        {
            ProjectId = projectId,
            Credential = credential
        }.Build();
    }

    throw new InvalidOperationException(
        $"Credenciales de Firebase no encontradas. Configura FIREBASE_SERVICE_ACCOUNT_JSON en Render o coloca el archivo en: {credentialPath}");
});

builder.Services.AddScoped<ComponenteRepository>();

// 3. Swagger / OpenAPI UI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseCors("frontend");

// Habilitar Swagger en /swagger
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "NexusPC Hardware API v1");
    c.RoutePrefix = "swagger";
});

// Rutas de información y monitoreo
app.MapGet("/", () => Results.Ok(new
{
    nombre = "API NexusPC // Hardware & Componentes",
    motor = "Google Cloud Firestore (NoSQL)",
    proyectoFirebase = projectId,
    estado = "Online",
    documentacion = "/swagger",
    endpoints = new[] { "/api/componentes", "/health", "/swagger" }
}));

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    api = "nexuspc",
    firebaseProject = projectId,
    timestamp = DateTime.UtcNow
}));

// Endpoints REST para Componentes
var api = app.MapGroup("/api/componentes");

static IResult FirestoreError(string contexto, Exception ex)
{
    Console.Error.WriteLine($"[{contexto}] Error: {ex}");
    return Results.Json(
        new { message = "No se pudo completar la operación en Firestore en este momento.", detail = ex.Message, code = "FIRESTORE_ERROR" },
        statusCode: StatusCodes.Status503ServiceUnavailable);
}

// Listar todos los componentes (con caché en memoria de 120s y respaldo ante fallos)
api.MapGet("/", async (ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await repo.GetAllAsync(ct));
    }
    catch (Exception ex)
    {
        return FirestoreError("GET /api/componentes", ex);
    }
});

// Obtener un componente por ID
api.MapGet("/{id}", async (string id, ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        var item = await repo.GetAsync(id, ct);
        return item is null ? Results.NotFound(new { message = $"Componente #{id} no encontrado." }) : Results.Ok(item);
    }
    catch (Exception ex)
    {
        return FirestoreError($"GET /api/componentes/{id}", ex);
    }
});

// Crear nuevo componente
api.MapPost("/", async (ComponenteInput input, ComponenteRepository repo, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(input.Nombre))
        return Results.BadRequest(new { message = "El nombre del producto es obligatorio." });
    if (input.Precio < 0 || input.Stock < 0)
        return Results.BadRequest(new { message = "El precio y el stock no pueden ser negativos." });

    try
    {
        var created = await repo.CreateAsync(input, ct);
        return Results.Created($"/api/componentes/{created.Id}", created);
    }
    catch (Exception ex)
    {
        return FirestoreError("POST /api/componentes", ex);
    }
});

// Actualizar componente con control de versiones y concurrencia optimista
api.MapPut("/{id}", async (string id, ComponenteUpdate input, ComponenteRepository repo, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(input.Nombre) || input.Precio < 0 || input.Stock < 0)
        return Results.BadRequest(new { message = "Verifica nombre, precio y stock." });

    try
    {
        var updated = await repo.UpdateAsync(id, input, ct);
        return updated is null
            ? Results.NotFound(new { message = $"Componente #{id} no encontrado." })
            : Results.Ok(updated);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { message = ex.Message, code = "VERSION_CONFLICT" });
    }
    catch (Exception ex)
    {
        return FirestoreError($"PUT /api/componentes/{id}", ex);
    }
});

// Borrado lógico (Soft delete) con verificación de versión
api.MapDelete("/{id}", async (string id, int? baseVersion, ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        var deleted = await repo.DeleteAsync(id, baseVersion ?? 1, ct);
        return deleted ? Results.NoContent() : Results.NotFound();
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { message = ex.Message, code = "VERSION_CONFLICT" });
    }
    catch (Exception ex)
    {
        return FirestoreError($"DELETE /api/componentes/{id}", ex);
    }
});

// Endpoint para sembrar catálogo inicial si la base de datos está vacía
api.MapPost("/seed", async (ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        var insertados = await repo.SeedInitialDataAsync(ct);
        return Results.Ok(new { message = $"Se insertaron {insertados} componentes iniciales en Firestore.", total = insertados });
    }
    catch (Exception ex)
    {
        return FirestoreError("POST /api/componentes/seed", ex);
    }
});

app.Run();
