using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia;

public sealed record Talla(string Nombre, decimal? Precio, bool Disponible);

public sealed record Producto(
    int Id, string Nombre, string Codigo, string Enlace, string Categoria,
    decimal? Precio, bool Disponible, IReadOnlyList<Talla> Tallas, string Descripcion);

/// <summary>Da los productos de la tienda. Permite usar un catálogo fijo en las pruebas.</summary>
public interface ICatalogo
{
    Task<IReadOnlyList<Producto>> ObtenerAsync(CancellationToken ct);

    /// <summary>Un producto con su precio y stock de este momento, sin caché. Null si no existe.</summary>
    Task<Producto?> ConsultarAhoraAsync(int id, CancellationToken ct);
}

/// <summary>
/// Lee el catálogo de la Store API pública de WooCommerce: solo lectura, sin claves y sin tocar la web.
/// Lo guarda en memoria; si la web no responde, sigue usando la última copia.
/// </summary>
public sealed partial class CatalogoTienda(
    IHttpClientFactory fabrica, IOptions<OpcionesTienda> opciones, TimeProvider reloj, ILogger<CatalogoTienda> log) : ICatalogo
{
    public const string NombreCliente = "tienda";
    private const int PorPagina = 100;
    private const int MaxPaginas = 20; // Por si la web devuelve un total absurdo.
    private static readonly TimeSpan EsperaTrasFallo = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _turno = new(1, 1);
    private IReadOnlyList<Producto>? _copia;
    private DateTimeOffset _vence = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<Producto>> ObtenerAsync(CancellationToken ct)
    {
        if (_copia is not null && reloj.GetUtcNow() < _vence) return _copia;
        await _turno.WaitAsync(ct);
        try
        {
            if (_copia is not null && reloj.GetUtcNow() < _vence) return _copia; // Otro hilo ya lo actualizó.
            try
            {
                _copia = await DescargarAsync(ct);
                _vence = reloj.GetUtcNow().AddMinutes(opciones.Value.MinutosCatalogo);
                log.LogInformation("Catálogo actualizado: {Cantidad} productos", _copia.Count);
            }
            catch (Exception ex) when (_copia is not null && !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "No se pudo actualizar el catálogo; se usa la copia anterior");
                _vence = reloj.GetUtcNow().Add(EsperaTrasFallo);
            }
            return _copia;
        }
        finally
        {
            _turno.Release();
        }
    }

    public async Task<Producto?> ConsultarAhoraAsync(int id, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        var http = fabrica.CreateClient(NombreCliente);
        var raiz = opciones.Value.UrlWeb.TrimEnd('/') + "/wp-json/wc/store/v1/products";
        using var r = await http.GetAsync($"{raiz}/{id}", ct);
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStreamAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || Entero(doc.RootElement, "id") != id) return null;
        var variaciones = await LeerTodoAsync(http, $"{raiz}?type=variation&parent={id}&", ct);
        return Construir([doc.RootElement], variaciones).FirstOrDefault();
    }

    private async Task<IReadOnlyList<Producto>> DescargarAsync(CancellationToken ct)
    {
        var http = fabrica.CreateClient(NombreCliente);
        var raiz = opciones.Value.UrlWeb.TrimEnd('/') + "/wp-json/wc/store/v1/products";
        var productos = await LeerTodoAsync(http, raiz + "?", ct);
        // Las tallas son variaciones: llegan todas juntas en otra consulta, con su precio y su stock.
        var variaciones = await LeerTodoAsync(http, raiz + "?type=variation&", ct);
        return Construir(productos, variaciones);
    }

    private static async Task<List<JsonElement>> LeerTodoAsync(HttpClient http, string url, CancellationToken ct)
    {
        List<JsonElement> todos = [];
        for (int pagina = 1, paginas = 1; pagina <= paginas && pagina <= MaxPaginas; pagina++)
        {
            using var r = await http.GetAsync($"{url}per_page={PorPagina}&page={pagina}", ct);
            r.EnsureSuccessStatusCode();
            if (r.Headers.TryGetValues("X-WP-TotalPages", out var v) && int.TryParse(v.FirstOrDefault(), out var total))
                paginas = total;
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStreamAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("La Store API no devolvió una lista de productos.");
            todos.AddRange(doc.RootElement.EnumerateArray().Select(e => e.Clone()));
        }
        return todos;
    }

    /// <summary>Une productos y variaciones. Es público para probarlo con respuestas guardadas.</summary>
    public static List<Producto> Construir(IEnumerable<JsonElement> productos, IEnumerable<JsonElement> variaciones)
    {
        var tallasPorProducto = variaciones
            .Where(v => Entero(v, "parent") > 0)
            .OrderBy(v => Entero(v, "id"))
            .GroupBy(v => Entero(v, "parent"))
            .ToDictionary(g => g.Key, g => g.Select(v => new Talla(
                NombreTalla(Texto(v, "variation")), Precio(v), Booleano(v, "is_in_stock"))).ToList());

        List<Producto> lista = [];
        foreach (var p in productos)
        {
            var id = Entero(p, "id");
            var nombre = Texto(p, "name");
            if (id <= 0 || nombre == "") continue;
            var tallas = tallasPorProducto.GetValueOrDefault(id) ?? [];
            var categoria = p.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array
                ? cats.EnumerateArray().Select(c => Texto(c, "name")).FirstOrDefault(n => n != "" && !n.Equals("Sin categorizar", StringComparison.OrdinalIgnoreCase))
                : null;
            var descripcion = Texto(p, "short_description");
            if (descripcion == "") descripcion = Texto(p, "description");

            lista.Add(new Producto(
                id, nombre, Texto(p, "sku"), Texto(p, "permalink"), categoria ?? "Otros",
                tallas.Count > 0 ? tallas.Where(t => t.Precio is not null).Min(t => t.Precio) : Precio(p),
                tallas.Count > 0 ? tallas.Any(t => t.Disponible) : Booleano(p, "is_in_stock"),
                tallas, Recortar(descripcion, 220)));
        }
        return lista;
    }

    /// <summary>El catálogo como texto para las instrucciones de la IA. El id permite pedir las herramientas.</summary>
    public static string ATexto(IEnumerable<Producto> productos)
    {
        var sb = new StringBuilder();
        foreach (var grupo in productos.GroupBy(p => p.Categoria).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.Append("\n## ").Append(grupo.Key).Append('\n');
            foreach (var p in grupo.OrderBy(p => p.Nombre, StringComparer.Ordinal))
            {
                sb.Append("- ").Append(p.Nombre).Append(" (id ").Append(p.Id).Append(')');
                if (p.Codigo != "") sb.Append(" [Cód. ").Append(p.Codigo).Append(']');
                sb.Append(" | ");
                if (p.Tallas.Count > 0)
                    sb.AppendJoin("; ", p.Tallas.Select(t => $"{t.Nombre}: {Soles(t.Precio)}{(t.Disponible ? "" : " (agotado)")}"));
                else
                    sb.Append(Soles(p.Precio)).Append(p.Disponible ? " | disponible" : " | agotado");
                if (p.Descripcion != "") sb.Append(" | ").Append(p.Descripcion);
                sb.Append(" | ").Append(p.Enlace).Append('\n');
            }
        }
        return sb.ToString().Trim();
    }

    public static string Soles(decimal? precio) =>
        precio is null ? "precio a consultar" : "S/ " + precio.Value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string NombreTalla(string variacion)
    {
        // "Talla: XXL" -> "XXL". Si hay varios atributos ("Talla: M, Color: Negro") se deja tal cual.
        var t = variacion.StartsWith("Talla:", StringComparison.OrdinalIgnoreCase) && !variacion.Contains(',')
            ? variacion[6..].Trim() : variacion;
        return t == "" ? "Única" : t;
    }

    private static decimal? Precio(JsonElement e)
    {
        // La Store API da los precios en la unidad menor (céntimos): "4900" con currency_minor_unit 2 = S/ 49.00.
        if (!e.TryGetProperty("prices", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (!decimal.TryParse(Texto(p, "price"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var valor)) return null;
        var decimales = p.TryGetProperty("currency_minor_unit", out var d) && d.TryGetInt32(out var n) ? Math.Clamp(n, 0, 6) : 2;
        return valor / (decimal)Math.Pow(10, decimales);
    }

    private static int Entero(JsonElement e, string campo) =>
        e.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static bool Booleano(JsonElement e, string campo) =>
        e.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Texto plano: sin etiquetas HTML, con las entidades (&amp;, &#8211;...) resueltas y sin espacios de más.</summary>
    private static string Texto(JsonElement e, string campo)
    {
        if (!e.TryGetProperty(campo, out var v) || v.ValueKind != JsonValueKind.String) return "";
        var sinEtiquetas = Etiqueta().Replace(v.GetString()!, " ");
        return Espacios().Replace(WebUtility.HtmlDecode(sinEtiquetas), " ").Trim();
    }

    private static string Recortar(string texto, int maximo) =>
        texto.Length <= maximo ? texto : texto[..maximo].TrimEnd() + "…";

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Etiqueta();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espacios();
}
