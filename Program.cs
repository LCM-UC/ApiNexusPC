using System.Security.Cryptography;
using System.Text;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Firestore;
using Microsoft.OpenApi.Models;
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
        var originsSource = !string.IsNullOrWhiteSpace(allowedOriginsEnv) ? allowedOriginsEnv : defaultOrigins;
        if (originsSource == "*")
        {
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
        else
        {
            var origins = originsSource.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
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

// 3. Swagger / OpenAPI UI con soporte Bearer Token
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "NexusPC Hardware API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Token obtenido en POST /api/auth/login. Ejemplo: Bearer {token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "HMAC"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

// 4. Credenciales de administrador configurables por entorno
var adminUser = Environment.GetEnvironmentVariable("ADMIN_USER") ?? "admin";
var adminEmail = Environment.GetEnvironmentVariable("ADMIN_EMAIL") ?? "admin@nexuspc.pe";
var adminPassword = Environment.GetEnvironmentVariable("ADMIN_PASSWORD") ?? "admin123";
var tokenSecret = Environment.GetEnvironmentVariable("ADMIN_TOKEN_SECRET") ?? "nexuspc-hmac-key-2026-prod";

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

// Helpers de autenticación HMAC y errores Firestore
static string Base64UrlEncode(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

static byte[] Base64UrlDecode(string input)
{
    var padded = input.Replace('-', '+').Replace('_', '/');
    return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
}

static (string Token, DateTime ExpiresAtUtc) CreateAdminToken(string email, string secret)
{
    var expiresAt = DateTime.UtcNow.AddHours(24);
    var payloadStr = $"{email}|{new DateTimeOffset(expiresAt).ToUnixTimeSeconds()}";
    var payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadStr));
    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
    var sigB64 = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(payloadB64)));
    return ($"{payloadB64}.{sigB64}", expiresAt);
}

static bool IsAuthorizedAdmin(HttpRequest request, string secret)
{
    var authHeader = request.Headers.Authorization.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        return false;

    var token = authHeader["Bearer ".Length..].Trim();
    var parts = token.Split('.');
    if (parts.Length != 2) return false;

    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
    var expectedSig = Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(parts[0])));
    var expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
    var actualBytes = Encoding.UTF8.GetBytes(parts[1]);
    if (expectedBytes.Length != actualBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        return false;

    try
    {
        var payload = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
        var fields = payload.Split('|');
        if (fields.Length != 2 || !long.TryParse(fields[1], out var expUnix)) return false;
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= expUnix;
    }
    catch
    {
        return false;
    }
}

static IResult UnauthorizedAdminResult() =>
    Results.Json(new { message = "Autenticación de administrador requerida.", code = "UNAUTHORIZED" }, statusCode: StatusCodes.Status401Unauthorized);

static IResult FirestoreError(string contexto, Exception ex)
{
    Console.Error.WriteLine($"[{contexto}] Error: {ex}");
    return Results.Json(
        new { message = "No se pudo completar la operación en Firestore en este momento.", detail = ex.Message, code = "FIRESTORE_ERROR" },
        statusCode: StatusCodes.Status503ServiceUnavailable);
}

// Endpoint de autenticación de administrador
app.MapPost("/api/auth/login", (AdminLoginRequest req) =>
{
    var userInput = (req.Usuario ?? "").Trim();
    var pwdInput = (req.Password ?? "").Trim();
    var validUser = string.Equals(userInput, adminUser, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(userInput, adminEmail, StringComparison.OrdinalIgnoreCase);

    if (!validUser || pwdInput != adminPassword)
    {
        return Results.Json(new { message = "Credenciales de administrador inválidas.", code = "INVALID_CREDENTIALS" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    var (token, expiresAtUtc) = CreateAdminToken(adminEmail, tokenSecret);
    return Results.Ok(new
    {
        token,
        nombre = "Administrador Nexus",
        email = adminEmail,
        rol = "ADMIN",
        expiresAtUtc
    });
});

// Endpoint centralizado de configuración comercial (tipo de cambio, IGV, cupones y estados)
app.MapGet("/api/config", () => Results.Ok(new
{
    tipoCambioPen = ComponenteRepository.TipoCambioPen,
    igvPorcentaje = ComponenteRepository.IgvPorcentaje,
    cupones = ComponenteRepository.CuponesDescuento,
    estadosPedido = ComponenteRepository.EstadosPedidoValidos
}));

// Endpoints REST para Componentes
var api = app.MapGroup("/api/componentes");

// Listar componentes con filtros opcionales (?categoria=&q=) y paginación (?page=&limit=)
api.MapGet("/", async (string? categoria, string? q, int? page, int? limit, ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        IEnumerable<Componente> items = await repo.GetAllAsync(ct);

        if (!string.IsNullOrWhiteSpace(categoria) && !string.Equals(categoria, "todas", StringComparison.OrdinalIgnoreCase))
        {
            items = items.Where(c => string.Equals(c.Categoria, categoria.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            items = items.Where(c =>
                c.Nombre.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.Marca.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.Descripcion.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = items.ToList();

        if (page.HasValue || limit.HasValue)
        {
            var pageNum = Math.Max(1, page ?? 1);
            var pageSize = Math.Clamp(limit ?? 12, 1, 100);
            var total = filtered.Count;
            var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
            var pagedItems = filtered.Skip((pageNum - 1) * pageSize).Take(pageSize).ToList();

            return Results.Ok(new
            {
                items = pagedItems,
                total,
                page = pageNum,
                limit = pageSize,
                totalPages
            });
        }

        return Results.Ok(filtered);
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

// Crear nuevo componente (Requiere Admin)
api.MapPost("/", async (HttpRequest httpRequest, ComponenteInput input, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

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

// Actualizar componente con control de versiones y concurrencia optimista (Requiere Admin)
api.MapPut("/{id}", async (HttpRequest httpRequest, string id, ComponenteUpdate input, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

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

// Borrado lógico (Soft delete) con verificación de versión (Requiere Admin)
api.MapDelete("/{id}", async (HttpRequest httpRequest, string id, int? baseVersion, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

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

// Endpoint público dedicado para descuento atómico de stock y registro de pedido
api.MapPost("/checkout", async (CheckoutRequest request, ComponenteRepository repo, CancellationToken ct) =>
{
    if (request.Items is null || request.Items.Count == 0 || request.Items.Any(i => string.IsNullOrWhiteSpace(i.Id) || i.Cantidad <= 0))
        return Results.BadRequest(new { message = "Lista de compra inválida." });

    try
    {
        var (componentes, pedido) = await repo.CheckoutAsync(request, ct);
        return Results.Ok(new { message = "Stock actualizado y pedido registrado.", pedido, componentes });
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { message = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { message = ex.Message, code = "STOCK_INSUFFICIENT" });
    }
    catch (Exception ex)
    {
        return FirestoreError("POST /api/componentes/checkout", ex);
    }
});

// Endpoints de Pedidos y Verificación de Garantía
var pedidosApi = app.MapGroup("/api/pedidos");

pedidosApi.MapGet("/{numeroPedido}", async (string numeroPedido, ComponenteRepository repo, CancellationToken ct) =>
{
    try
    {
        var pedido = await repo.GetPedidoAsync(numeroPedido, ct);
        return pedido is null ? Results.NotFound(new { message = $"Pedido {numeroPedido} no encontrado." }) : Results.Ok(pedido);
    }
    catch (Exception ex)
    {
        return FirestoreError($"GET /api/pedidos/{numeroPedido}", ex);
    }
});

pedidosApi.MapGet("/", async (HttpRequest httpRequest, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

    try
    {
        return Results.Ok(await repo.GetPedidosAsync(ct));
    }
    catch (Exception ex)
    {
        return FirestoreError("GET /api/pedidos", ex);
    }
});

pedidosApi.MapPatch("/{numeroPedido}/estado", async (HttpRequest httpRequest, string numeroPedido, PedidoEstadoUpdate input, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

    try
    {
        var updated = await repo.UpdatePedidoEstadoAsync(numeroPedido, input.Estado, ct);
        return updated is null
            ? Results.NotFound(new { message = $"Pedido {numeroPedido} no encontrado." })
            : Results.Ok(updated);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    catch (Exception ex)
    {
        return FirestoreError($"PATCH /api/pedidos/{numeroPedido}/estado", ex);
    }
});

// Endpoint para sembrar catálogo inicial si la base de datos está vacía (Requiere Admin)
api.MapPost("/seed", async (HttpRequest httpRequest, ComponenteRepository repo, CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(httpRequest, tokenSecret))
        return UnauthorizedAdminResult();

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
