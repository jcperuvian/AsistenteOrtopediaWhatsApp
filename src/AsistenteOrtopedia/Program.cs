using Anthropic;
using AsistenteOrtopedia;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---- Configuración ----
var seccionWhatsApp = builder.Configuration.GetSection("WhatsApp");
var seccionIa = builder.Configuration.GetSection("Ia");
var seccionPrivacidad = builder.Configuration.GetSection("Privacidad");
var seccionTienda = builder.Configuration.GetSection("Tienda");
builder.Services.Configure<OpcionesWhatsApp>(seccionWhatsApp);
builder.Services.Configure<OpcionesIa>(seccionIa);
builder.Services.Configure<OpcionesPrivacidad>(seccionPrivacidad);
builder.Services.Configure<OpcionesTienda>(seccionTienda);
var whatsApp = seccionWhatsApp.Get<OpcionesWhatsApp>() ?? new();
var ia = seccionIa.Get<OpcionesIa>() ?? new();
var privacidad = seccionPrivacidad.Get<OpcionesPrivacidad>() ?? new();
whatsApp.Validar(builder.Environment.IsDevelopment());
privacidad.Validar(builder.Environment.IsDevelopment());
// En Azure la ruta es %HOME%\data\asistente.db: esa carpeta se conserva entre publicaciones.
var conexion = Environment.ExpandEnvironmentVariables(builder.Configuration.GetConnectionString("BaseDatos")!);
builder.Logging.AddAzureWebAppDiagnostics(); // Fuera de Azure no hace nada.

// ---- Servicios ----
builder.Services.AddDbContext<BaseDatos>(o => o.UseSqlite(conexion).AddInterceptors(new EsperarTurno()));
builder.Services.AddSingleton<ColaMensajes>();
builder.Services.AddScoped<WebhookWhatsApp>();
builder.Services.AddHostedService<ProcesadorMensajes>();
builder.Services.AddSingleton<LimpiezaMensajes>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LimpiezaMensajes>());

// El catálogo se lee de la web de la tienda (solo lectura) y se comparte entre todas las conversaciones.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(CatalogoTienda.NombreCliente, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("AsistenteOrtopedia/1.0");
});
builder.Services.AddSingleton<ICatalogo, CatalogoTienda>();
builder.Services.AddSingleton<HerramientasTienda>();

if (whatsApp.Simulado)
{
    builder.Services.AddSingleton<ClienteSimulado>();
    builder.Services.AddSingleton<IClienteWhatsApp>(sp => sp.GetRequiredService<ClienteSimulado>());
}
else
{
    builder.Services.AddHttpClient<IClienteWhatsApp, ClienteCloudApi>(c => c.Timeout = TimeSpan.FromSeconds(20));
}

if (ia.Demo)
{
    builder.Services.AddSingleton<IAgenteIa, AgenteDemo>();
}
else
{
    builder.Services.AddSingleton(_ => new AnthropicClient { Timeout = TimeSpan.FromSeconds(60) });
    builder.Services.AddSingleton<IAgenteIa, AgenteClaude>();
}

var app = builder.Build();

using (var ambito = app.Services.CreateScope())
{
    var db = ambito.ServiceProvider.GetRequiredService<BaseDatos>().Database;
    await db.EnsureCreatedAsync();
    // EF crea la base en modo WAL, que no es fiable en discos de red como el de App Service.
    await db.ExecuteSqlRawAsync("PRAGMA journal_mode=DELETE");
}

// ---- Endpoints ----
app.MapGet("/salud", () => Results.Ok(new { estado = "ok" }));
app.MapGet("/privacidad", () =>
    Results.Content(PaginaPrivacidad.Crear(privacidad, !ia.Demo), "text/html; charset=utf-8"));

// Meta llama a este GET al registrar el webhook, para comprobar que es tuyo.
app.MapGet("/webhook", (HttpRequest r) =>
    r.Query["hub.mode"] == "subscribe"
    && whatsApp.TokenVerificacion != ""
    && r.Query["hub.verify_token"] == whatsApp.TokenVerificacion
        ? Results.Text(r.Query["hub.challenge"].ToString())
        : Results.StatusCode(StatusCodes.Status403Forbidden));

// Aquí llegan los mensajes. Se guardan, se encolan y se responde 200 enseguida: si tardas, Meta reintenta.
app.MapPost("/webhook", async (HttpRequest r, WebhookWhatsApp webhook, CancellationToken ct) =>
{
    using var memoria = new MemoryStream();
    await r.Body.CopyToAsync(memoria, ct);
    return await webhook.RecibirAsync(memoria.ToArray(), r.Headers["X-Hub-Signature-256"], ct) switch
    {
        ResultadoWebhook.Aceptado => Results.Ok(),
        ResultadoWebhook.FirmaInvalida => Results.Unauthorized(),
        _ => Results.BadRequest()
    };
}).WithMetadata(new RequestSizeLimitAttribute(3 * 1024 * 1024)); // Es público: se limita el tamaño.

if (whatsApp.Simulado) Simulador.Mapear(app);

app.Run();

public partial class Program;
