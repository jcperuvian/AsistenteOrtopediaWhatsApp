using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using AsistenteOrtopedia;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia.Tests;

/// <summary>Catálogo fijo: las pruebas no salen a Internet.</summary>
public sealed class CatalogoFijo : ICatalogo
{
    public static readonly IReadOnlyList<Producto> Productos =
    [
        new(1, "FAJA LUMBAR CON SOPORTE", "0101", "https://tienda.test/producto/faja-lumbar/", "FAJAS", 85m, true,
            [new("M", 85m, true), new("L", 85m, false)], "Soporte para la zona lumbar."),
        new(2, "RODILLERA ARTICULADA", "0202", "https://tienda.test/producto/rodillera/", "RODILLERAS", 120m, false, [], ""),
        new(3, "BASTÓN DE ALUMINIO", "", "https://tienda.test/producto/baston/", "AYUDAS", 49.9m, true, [], "")
    ];

    /// <summary>Simula que la web no responde a la consulta en vivo.</summary>
    public bool WebCaida { get; set; }

    public Task<IReadOnlyList<Producto>> ObtenerAsync(CancellationToken ct) => Task.FromResult(Productos);

    public Task<Producto?> ConsultarAhoraAsync(int id, CancellationToken ct) => WebCaida
        ? Task.FromException<Producto?>(new HttpRequestException("caída"))
        : Task.FromResult(Productos.FirstOrDefault(p => p.Id == id));
}

public sealed class Aplicacion(params (string Clave, string Valor)[] ajustes) : WebApplicationFactory<Program>
{
    public const string Secreto = "secreto-prueba", IdNumero = "111222333";

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseEnvironment("Development");
        b.UseSetting("WhatsApp:Simulado", "true");
        b.UseSetting("WhatsApp:SecretoApp", Secreto);
        b.UseSetting("WhatsApp:IdNumeroTelefono", IdNumero);
        b.UseSetting("WhatsApp:TokenVerificacion", "mi-token");
        b.UseSetting("Ia:Demo", "true");
        var archivo = Path.Combine(Path.GetTempPath(), $"asistente-{Guid.NewGuid():N}.db");
        b.UseSetting("ConnectionStrings:BaseDatos", $"Data Source={archivo};Pooling=False");
        foreach (var (clave, valor) in ajustes) b.UseSetting(clave, valor);
        b.ConfigureTestServices(s => s.AddSingleton<ICatalogo, CatalogoFijo>());
    }

    public ClienteSimulado WhatsApp => Services.GetRequiredService<ClienteSimulado>();

    public async Task<HttpStatusCode> EnviarAsync(byte[] cuerpo, string? firma)
    {
        using var http = CreateClient();
        using var solicitud = new HttpRequestMessage(HttpMethod.Post, "/webhook") { Content = new ByteArrayContent(cuerpo) };
        if (firma is not null) solicitud.Headers.Add("X-Hub-Signature-256", firma);
        return (await http.SendAsync(solicitud)).StatusCode;
    }

    public async Task<string[]> EsperarRespuestasAsync(int cantidad)
    {
        for (var i = 0; i < 100 && WhatsApp.Enviados.Count < cantidad; i++) await Task.Delay(50);
        return [.. WhatsApp.Enviados];
    }
}

public class WebhookTests
{
    private static byte[] Webhook(string id, string texto) => Simulador.CrearWebhook(id, texto, Aplicacion.IdNumero, "51900000000");
    private static string Firma(byte[] c) => WebhookWhatsApp.Firmar(c, Aplicacion.Secreto);

    [Fact]
    public async Task Verificacion_devuelve_el_challenge_solo_con_el_token_correcto()
    {
        using var app = new Aplicacion();
        var http = app.CreateClient();
        Assert.Equal("12345", await http.GetStringAsync("/webhook?hub.mode=subscribe&hub.verify_token=mi-token&hub.challenge=12345"));
        var mala = await http.GetAsync("/webhook?hub.mode=subscribe&hub.verify_token=otro&hub.challenge=12345");
        Assert.Equal(HttpStatusCode.Forbidden, mala.StatusCode);
    }

    [Fact]
    public async Task Rechaza_webhooks_sin_firma_o_manipulados()
    {
        using var app = new Aplicacion();
        var original = Webhook("w1", "hola");
        Assert.Equal(HttpStatusCode.Unauthorized, await app.EnviarAsync(original, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.EnviarAsync(Webhook("w1", "otro texto"), Firma(original)));
    }

    [Fact]
    public async Task Responde_y_no_duplica_si_Meta_reintenta()
    {
        using var app = new Aplicacion();
        var c = Webhook("w1", "¿Tienen fajas lumbares?");
        Assert.Equal(HttpStatusCode.OK, await app.EnviarAsync(c, Firma(c)));
        Assert.Equal(HttpStatusCode.OK, await app.EnviarAsync(c, Firma(c)));
        var otro = Webhook("w2", "horario");
        await app.EnviarAsync(otro, Firma(otro));

        // La cola es secuencial: si el duplicado se hubiera procesado, habría tres respuestas.
        var r = await app.EsperarRespuestasAsync(2);
        Assert.Equal(2, r.Length);
        Assert.Contains("*FAJA LUMBAR CON SOPORTE*: S/ 85.00", r[0]);
        Assert.Contains("lunes a sábado", r[1]);
    }

    [Fact]
    public async Task Ignora_estados_y_eventos_de_otro_numero()
    {
        using var app = new Aplicacion();
        var ajeno = Simulador.CrearWebhook("w1", "hola", "999", "51900000000");
        Assert.Equal(HttpStatusCode.OK, await app.EnviarAsync(ajeno, Firma(ajeno)));
        var estado = Encoding.UTF8.GetBytes($$$"""
            {"object":"whatsapp_business_account","entry":[{"changes":[{"field":"messages","value":{
            "metadata":{"phone_number_id":"{{{Aplicacion.IdNumero}}}"},
            "statuses":[{"id":"x","status":"failed","errors":[{"code":131047,"title":"Re-engagement message"}]}]}}]}]}
            """);
        Assert.Equal(HttpStatusCode.OK, await app.EnviarAsync(estado, Firma(estado)));
        var bueno = Webhook("w2", "horario");
        await app.EnviarAsync(bueno, Firma(bueno));
        Assert.Single(await app.EsperarRespuestasAsync(1));
    }

    [Fact]
    public async Task Avisa_cuando_el_mensaje_no_es_texto()
    {
        using var app = new Aplicacion();
        var audio = Encoding.UTF8.GetBytes($$$"""
            {"entry":[{"changes":[{"field":"messages","value":{"metadata":{"phone_number_id":"{{{Aplicacion.IdNumero}}}"},
            "messages":[{"id":"w1","from":"51900000000","type":"audio","audio":{"id":"1"}}]}}]}]}
            """);
        await app.EnviarAsync(audio, Firma(audio));
        Assert.Contains("solo puedo leer mensajes de texto", Assert.Single(await app.EsperarRespuestasAsync(1)));
    }

    [Fact]
    public async Task Pasado_el_limite_responde_un_aviso_sin_consultar_al_agente()
    {
        using var app = new Aplicacion(("Ia:LimiteHora", "2"));
        foreach (var id in new[] { "w1", "w2", "w3" })
        {
            var c = Webhook(id, "horario");
            await app.EnviarAsync(c, Firma(c));
        }
        var r = await app.EsperarRespuestasAsync(3);
        Assert.Contains("lunes a sábado", r[1]);
        Assert.Contains("muchos mensajes", r[2]);
    }
}

/// <summary>Intercepta las llamadas HTTP: comprueba qué se enviaría a Meta o a Claude sin salir a Internet.</summary>
public sealed class HttpFalso(params string[] respuestas) : HttpMessageHandler
{
    public List<(Uri Url, string? Autorizacion, JsonElement Cuerpo)> Solicitudes { get; } = [];
    public HttpStatusCode Estado { get; init; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage s, CancellationToken ct)
    {
        Solicitudes.Add((s.RequestUri!, s.Headers.Authorization?.ToString(),
            JsonDocument.Parse(await s.Content!.ReadAsStringAsync(ct)).RootElement));
        return new(Estado) { Content = new StringContent(respuestas[Solicitudes.Count - 1], Encoding.UTF8, "application/json") };
    }
}

public class ClienteCloudApiTests
{
    private static ClienteCloudApi Crear(HttpFalso h) =>
        new(new HttpClient(h), Options.Create(new OpcionesWhatsApp { IdNumeroTelefono = "111", TokenAcceso = "tok" }));

    [Fact]
    public async Task Envia_el_formato_de_Cloud_API_por_telefono_o_por_BSUID()
    {
        const string ok = """{"messages":[{"id":"wamid.1"}]}""";
        var http = new HttpFalso(ok, ok);
        var cliente = Crear(http);
        Assert.Equal("wamid.1", await cliente.EnviarTextoAsync(new("51900000000", "PE.1"), "hola", default));
        await cliente.EnviarTextoAsync(new(null, "PE.1"), "hola", default);

        var (url, autorizacion, cuerpo) = http.Solicitudes[0];
        Assert.Equal("https://graph.facebook.com/v26.0/111/messages", url.ToString());
        Assert.Equal("Bearer tok", autorizacion);
        Assert.Equal("whatsapp", cuerpo.GetProperty("messaging_product").GetString());
        Assert.Equal("51900000000", cuerpo.GetProperty("to").GetString());
        Assert.Equal("hola", cuerpo.GetProperty("text").GetProperty("body").GetString());
        Assert.Equal("PE.1", http.Solicitudes[1].Cuerpo.GetProperty("recipient").GetString());
        Assert.False(http.Solicitudes[1].Cuerpo.TryGetProperty("to", out _));
    }

    [Fact]
    public async Task El_error_incluye_el_codigo_de_Meta()
    {
        var cliente = Crear(new HttpFalso("""{"error":{"code":190}}""") { Estado = HttpStatusCode.Unauthorized });
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => cliente.EnviarTextoAsync(new("1", "1"), "hola", default));
        Assert.Contains("190", ex.Message);
    }
}

public class AgenteClaudeTests
{
    private static string Respuesta(string fin, string contenido) => $$$"""
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{{{contenido}}}],
         "stop_reason":"{{{fin}}}","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
        """;

    private static AgenteClaude Crear(HttpFalso h)
    {
        var catalogo = new CatalogoFijo();
        return new(new AnthropicClient { ApiKey = "prueba", HttpClient = new HttpClient(h) }, catalogo,
            new HerramientasTienda(catalogo, NullLogger<HerramientasTienda>.Instance),
            Options.Create(new OpcionesIa()), Options.Create(new OpcionesTienda()), NullLogger<AgenteClaude>.Instance);
    }

    private const string Pedido = """
        {"type":"thinking","thinking":"","signature":"firma"},
        {"type":"tool_use","id":"toolu_1","name":"armar_pedido",
         "input":{"lineas":[{"producto_id":1,"talla":"m","cantidad":2},{"producto_id":3,"cantidad":1}]}}
        """;

    [Fact]
    public async Task Envia_instrucciones_y_catalogo_en_cache_y_adapta_el_formato()
    {
        var http = new HttpFalso(Respuesta("end_turn", """
            {"type":"thinking","thinking":"","signature":"firma"},
            {"type":"text","text":"Tenemos la **FAJA LUMBAR** a S/ 85.00: [ver producto](https://tienda.test/producto/faja-lumbar/)"}
            """));

        var texto = await Crear(http).ResponderAsync([new(true, "hola"), new(false, "¡Hola!"), new(true, "¿faja?")], default);

        Assert.Equal("Tenemos la *FAJA LUMBAR* a S/ 85.00: ver producto: https://tienda.test/producto/faja-lumbar/", texto);
        var cuerpo = http.Solicitudes[0].Cuerpo;
        Assert.Equal("claude-haiku-5-5", cuerpo.GetProperty("model").GetString());
        Assert.Equal("low", cuerpo.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal(["consultar_stock", "armar_pedido"],
            cuerpo.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var sistema = cuerpo.GetProperty("system");
        Assert.Contains("ORTOPEDIA PAZLEY VIDA", sistema[0].GetProperty("text").GetString());
        Assert.Contains("FAJA LUMBAR CON SOPORTE (id 1) [Cód. 0101] | M: S/ 85.00; L: S/ 85.00 (agotado)", sistema[1].GetProperty("text").GetString());
        Assert.Equal("ephemeral", sistema[1].GetProperty("cache_control").GetProperty("type").GetString());
        var mensajes = cuerpo.GetProperty("messages");
        Assert.Equal(3, mensajes.GetArrayLength());
        Assert.Equal("assistant", mensajes[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task Ejecuta_la_herramienta_que_pide_la_IA_y_le_devuelve_el_resultado()
    {
        var http = new HttpFalso(Respuesta("tool_use", Pedido),
            Respuesta("end_turn", """{"type":"text","text":"Serían **S/ 219.90** en total."}"""));

        Assert.Equal("Serían *S/ 219.90* en total.", await Crear(http).ResponderAsync([new(true, "2 fajas M y un bastón")], default));

        Assert.Equal(2, http.Solicitudes.Count);
        var mensajes = http.Solicitudes[1].Cuerpo.GetProperty("messages");
        Assert.Equal(3, mensajes.GetArrayLength());
        // La respuesta de la IA vuelve intacta, con su razonamiento y su pedido de herramienta.
        var asistente = mensajes[1].GetProperty("content");
        Assert.Equal("thinking", asistente[0].GetProperty("type").GetString());
        Assert.Equal("toolu_1", asistente[1].GetProperty("id").GetString());
        // El total lo calcula el backend: 2 × S/ 85.00 + S/ 49.90.
        var resultado = mensajes[2].GetProperty("content")[0];
        Assert.Equal("tool_result", resultado.GetProperty("type").GetString());
        Assert.Equal("toolu_1", resultado.GetProperty("tool_use_id").GetString());
        Assert.False(resultado.TryGetProperty("is_error", out var e) && e.GetBoolean());
        var json = JsonDocument.Parse(resultado.GetProperty("content").GetString()!).RootElement;
        Assert.Equal("S/ 219.90", json.GetProperty("total").GetString());
        Assert.Equal("S/ 170.00", json.GetProperty("lineas")[0].GetProperty("subtotal").GetString());
        Assert.Equal("M", json.GetProperty("lineas")[0].GetProperty("talla").GetString());
    }

    [Fact]
    public async Task Corta_si_la_IA_pide_herramientas_sin_fin()
    {
        var http = new HttpFalso([.. Enumerable.Repeat(Respuesta("tool_use", Pedido), AgenteClaude.MaxVueltas)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Crear(http).ResponderAsync([new(true, "x")], default));
        Assert.Equal(AgenteClaude.MaxVueltas, http.Solicitudes.Count);
    }

    [Fact]
    public async Task Si_la_IA_se_niega_responde_un_texto_fijo()
    {
        var http = new HttpFalso(Respuesta("refusal", ""));
        Assert.Contains("no puedo ayudarte", await Crear(http).ResponderAsync([new(true, "x")], default));
    }
}

public class HerramientasTests
{
    private readonly CatalogoFijo _catalogo = new();
    private HerramientasTienda Crear() => new(_catalogo, NullLogger<HerramientasTienda>.Instance);

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public async Task Consultar_stock_da_la_talla_pedida_con_datos_de_la_web()
    {
        var (r, error) = await Crear().EjecutarAsync("consultar_stock", Args("""{"producto_id":1,"talla":"l"}"""), default);
        Assert.False(error);
        var json = JsonDocument.Parse(r).RootElement;
        var talla = Assert.Single(json.GetProperty("tallas").EnumerateArray());
        Assert.Equal("L", talla.GetProperty("talla").GetString());
        Assert.False(talla.GetProperty("disponible").GetBoolean());
        Assert.Equal("web, en este momento", json.GetProperty("fuente").GetString());
    }

    [Fact]
    public async Task Si_la_web_no_responde_usa_la_copia_y_lo_avisa()
    {
        _catalogo.WebCaida = true;
        var (r, error) = await Crear().EjecutarAsync("consultar_stock", Args("""{"producto_id":3}"""), default);
        Assert.False(error);
        Assert.Contains("copia del catálogo", JsonDocument.Parse(r).RootElement.GetProperty("fuente").GetString());
    }

    [Theory]
    [InlineData("""{"producto_id":99}""", "no hay ningún producto con id 99")]
    [InlineData("""{"producto_id":"1"}""", "producto_id válido")]
    [InlineData("""{"producto_id":1,"talla":"XXL"}""", "no tiene la talla XXL. Sus tallas son: M, L")]
    public async Task Consultar_stock_valida_los_argumentos(string args, string mensaje)
    {
        var (r, error) = await Crear().EjecutarAsync("consultar_stock", Args(args), default);
        Assert.True(error);
        Assert.Contains(mensaje, r, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"lineas":[{"producto_id":1,"cantidad":1}]}""", "necesita talla (M, L)")]
    [InlineData("""{"lineas":[{"producto_id":1,"talla":"L","cantidad":1}]}""", "talla L está agotado")]
    [InlineData("""{"lineas":[{"producto_id":2,"cantidad":1}]}""", "RODILLERA ARTICULADA está agotado")]
    [InlineData("""{"lineas":[{"producto_id":3,"cantidad":0}]}""", "cantidad debe ser de 1 a 20")]
    [InlineData("""{"lineas":[{"producto_id":3,"cantidad":1.5}]}""", "cantidad debe ser de 1 a 20")]
    [InlineData("""{"lineas":[]}""", "de 1 a 10 productos")]
    [InlineData("""{}""", "Falta la lista")]
    public async Task Armar_pedido_rechaza_lo_que_no_se_puede_vender(string args, string mensaje)
    {
        var (r, error) = await Crear().EjecutarAsync("armar_pedido", Args(args), default);
        Assert.True(error);
        Assert.Contains(mensaje, r);
    }

    [Fact]
    public async Task Una_herramienta_desconocida_es_un_error()
    {
        var (r, error) = await Crear().EjecutarAsync("borrar_todo", Args("{}"), default);
        Assert.True(error);
        Assert.Contains("no existe", r);
    }
}

public class AgenteDemoTests
{
    private static Task<string> Preguntar(string texto) =>
        new AgenteDemo(new CatalogoFijo(), Options.Create(new OpcionesTienda())).ResponderAsync([new(true, texto)], default);

    [Fact]
    public async Task Busca_productos_sin_importar_tildes_ni_plurales()
    {
        var r = await Preguntar("¿Venden BASTONES?");
        Assert.Contains("*BASTÓN DE ALUMINIO*: S/ 49.90", r);
        Assert.Contains("https://tienda.test/producto/baston/", r);
        Assert.Contains("tallas: M, L (agotada)", await Preguntar("faja lumbar"));
        Assert.Contains("(agotado)", await Preguntar("rodilleras"));
    }

    [Theory]
    [InlineData("¿A qué hora abren?", "lunes a sábado")]
    [InlineData("¿Dónde están?", "Honorio Delgado")]
    [InlineData("¿Cómo compro?", "Mis Compras")]
    [InlineData("medias de compresión", "Pregúntame por un producto")] // "compresión" no es "comprar".
    public async Task Responde_las_preguntas_frecuentes(string pregunta, string esperado) =>
        Assert.Contains(esperado, await Preguntar(pregunta));
}

/// <summary>Responde según la dirección pedida, con las cabeceras de paginación de WordPress.</summary>
public sealed class WebFalsa : HttpMessageHandler
{
    public Dictionary<string, (string Json, int Paginas)> Paginas { get; } = [];
    public bool Caida { get; set; }
    public List<string> Pedidas { get; } = [];
    public HashSet<string> NoExisten { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage s, CancellationToken ct)
    {
        var url = s.RequestUri!.PathAndQuery;
        Pedidas.Add(url);
        if (NoExisten.Contains(url)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (Caida || !Paginas.TryGetValue(url, out var p)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(p.Json, Encoding.UTF8, "application/json") };
        r.Headers.Add("X-WP-TotalPages", p.Paginas.ToString());
        return Task.FromResult(r);
    }
}

public sealed class RelojFalso : TimeProvider
{
    public DateTimeOffset Ahora { get; set; } = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Ahora;
}

public sealed class FabricaFalsa(HttpMessageHandler h) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(h, disposeHandler: false);
}

public class CatalogoTiendaTests
{
    private const string Ruta = "/wp-json/wc/store/v1/products";

    private static string Producto(int id, string nombre, string tipo, bool stock, string precio = "4900") => $$"""
        {"id":{{id}},"name":"{{nombre}}","type":"{{tipo}}","sku":"S{{id}}","permalink":"https://tienda.test/p/{{id}}/",
         "short_description":"","description":"<p>Uso diario &amp; c&oacute;modo.</p>",
         "prices":{"price":"{{precio}}","currency_minor_unit":2},"is_in_stock":{{(stock ? "true" : "false")}},
         "categories":[{"name":"FAJAS &amp; SOPORTES"}]}
        """;

    private static string Variacion(int id, int padre, string talla, bool stock, string precio) => $$"""
        {"id":{{id}},"parent":{{padre}},"name":"x","variation":"Talla: {{talla}}",
         "prices":{"price":"{{precio}}","currency_minor_unit":2},"is_in_stock":{{(stock ? "true" : "false")}}}
        """;

    private static (CatalogoTienda Catalogo, WebFalsa Web, RelojFalso Reloj) Crear()
    {
        var web = new WebFalsa();
        web.Paginas[$"{Ruta}?per_page=100&page=1"] = ($"[{Producto(1, "FAJA", "variable", true)}]", 2);
        web.Paginas[$"{Ruta}?per_page=100&page=2"] = ($"[{Producto(2, "BASTÓN", "simple", false, "12990")}]", 2);
        web.Paginas[$"{Ruta}?type=variation&per_page=100&page=1"] =
            ($"[{Variacion(11, 1, "L", false, "9000")},{Variacion(10, 1, "M", true, "8500")}]", 1);
        var reloj = new RelojFalso();
        var catalogo = new CatalogoTienda(new FabricaFalsa(web),
            Options.Create(new OpcionesTienda { UrlWeb = "https://tienda.test/" }), reloj, NullLogger<CatalogoTienda>.Instance);
        return (catalogo, web, reloj);
    }

    [Fact]
    public async Task Lee_todas_las_paginas_y_une_las_tallas_con_su_producto()
    {
        var (catalogo, _, _) = Crear();
        var lista = await catalogo.ObtenerAsync(default);

        Assert.Equal(2, lista.Count);
        var faja = lista[0];
        Assert.Equal(["M", "L"], faja.Tallas.Select(t => t.Nombre));
        Assert.Equal(85m, faja.Precio); // El menor de sus tallas.
        Assert.True(faja.Disponible);
        Assert.Equal("FAJAS & SOPORTES", faja.Categoria);
        Assert.Equal("Uso diario & cómodo.", faja.Descripcion);
        Assert.Equal(129.90m, lista[1].Precio);
        Assert.False(lista[1].Disponible);

        var texto = CatalogoTienda.ATexto(lista);
        Assert.Contains("- FAJA (id 1) [Cód. S1] | M: S/ 85.00; L: S/ 90.00 (agotado) | Uso diario & cómodo. | https://tienda.test/p/1/", texto);
        Assert.Contains("- BASTÓN (id 2) [Cód. S2] | S/ 129.90 | agotado", texto);
    }

    [Fact]
    public async Task Guarda_la_copia_y_la_sigue_usando_si_la_web_cae()
    {
        var (catalogo, web, reloj) = Crear();
        await catalogo.ObtenerAsync(default);
        var pedidas = web.Pedidas.Count;

        await catalogo.ObtenerAsync(default);
        Assert.Equal(pedidas, web.Pedidas.Count); // Dentro de la hora no vuelve a pedir.

        web.Caida = true;
        reloj.Ahora = reloj.Ahora.AddMinutes(61);
        Assert.Equal(2, (await catalogo.ObtenerAsync(default)).Count);
    }

    [Fact]
    public async Task Consulta_un_producto_en_vivo_sin_usar_la_copia()
    {
        var (catalogo, web, _) = Crear();
        web.Paginas[$"{Ruta}/1"] = (Producto(1, "FAJA", "variable", true), 1);
        web.Paginas[$"{Ruta}?type=variation&parent=1&per_page=100&page=1"] = ($"[{Variacion(10, 1, "M", false, "8500")}]", 1);

        var faja = await catalogo.ConsultarAhoraAsync(1, default);

        Assert.NotNull(faja);
        Assert.False(Assert.Single(faja.Tallas).Disponible);
        Assert.False(faja.Disponible);
        Assert.DoesNotContain(web.Pedidas, u => u.Contains("page=1") && !u.Contains("parent")); // No descargó el catálogo.
        web.NoExisten.Add($"{Ruta}/7");
        Assert.Null(await catalogo.ConsultarAhoraAsync(7, default)); // 404: el producto no existe.
    }

    [Fact]
    public async Task Sin_copia_previa_el_fallo_de_la_web_llega_al_llamador()
    {
        var (catalogo, web, _) = Crear();
        web.Caida = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => catalogo.ObtenerAsync(default));
    }
}

public class PrivacidadTests
{
    private static async Task EnviarAsync(Aplicacion app, string id, string texto, string telefono)
    {
        var c = Simulador.CrearWebhook(id, texto, Aplicacion.IdNumero, telefono);
        Assert.Equal(HttpStatusCode.OK, await app.EnviarAsync(c, WebhookWhatsApp.Firmar(c, Aplicacion.Secreto)));
    }

    private static T ConBase<T>(Aplicacion app, Func<BaseDatos, T> f)
    {
        using var ambito = app.Services.CreateScope();
        return f(ambito.ServiceProvider.GetRequiredService<BaseDatos>());
    }

    [Fact]
    public async Task Borrar_mis_datos_elimina_solo_la_conversacion_de_quien_lo_pide()
    {
        using var app = new Aplicacion();
        await EnviarAsync(app, "a1", "horario", "51900000001");
        await EnviarAsync(app, "b1", "horario", "51900000002");
        await EnviarAsync(app, "a2", "Borrar mis datos.", "51900000001");

        Assert.Contains("borré tu conversación", (await app.EsperarRespuestasAsync(3))[2]);
        var mensajes = ConBase(app, db => db.Mensajes.ToList());
        Assert.Equal(2, mensajes.Count); // Pregunta y respuesta del otro contacto.
        Assert.Single(mensajes.Select(m => m.Contacto).Distinct());
        Assert.Contains(mensajes, m => m.IdWhatsApp == "b1");
    }

    [Fact]
    public async Task Borra_los_mensajes_que_superan_el_plazo()
    {
        using var app = new Aplicacion();
        ConBase(app, db =>
        {
            db.AddRange(
                new Mensaje { Contacto = "1", Texto = "viejo", FechaUtc = DateTime.UtcNow.AddDays(-31) },
                new Mensaje { Contacto = "1", Texto = "reciente", FechaUtc = DateTime.UtcNow.AddDays(-29) });
            return db.SaveChanges();
        });
        await app.Services.GetRequiredService<LimpiezaMensajes>().BorrarAntiguosAsync(default);
        Assert.Equal("reciente", Assert.Single(ConBase(app, db => db.Mensajes.ToList())).Texto);
    }

    [Fact]
    public void La_pagina_escapa_los_datos_y_solo_menciona_la_IA_si_se_usa()
    {
        var o = new OpcionesPrivacidad { Responsable = "<b>Ana</b>", Contacto = "ana@example.com" };
        var sinIa = PaginaPrivacidad.Crear(o, usaIa: false);
        Assert.DoesNotContain("<b>Ana</b>", sinIa);
        Assert.DoesNotContain("Anthropic", sinIa);
        Assert.Contains("Anthropic", PaginaPrivacidad.Crear(o, usaIa: true));
    }

    [Fact]
    public void Fuera_de_desarrollo_exige_responsable_y_contacto()
    {
        Assert.Throws<InvalidOperationException>(() => new OpcionesPrivacidad().Validar(esDesarrollo: false));
        new OpcionesPrivacidad().Validar(esDesarrollo: true);
    }
}
