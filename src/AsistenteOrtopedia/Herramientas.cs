using System.Text.Json;
using Anthropic.Models.Messages;

namespace AsistenteOrtopedia;

/// <summary>
/// Herramientas que la IA puede pedir (function calling). La IA decide cuándo usarlas y con qué datos;
/// el backend valida cada argumento como una entrada externa y responde con datos de la tienda, nunca inventados.
/// </summary>
public sealed class HerramientasTienda(ICatalogo catalogo, ILogger<HerramientasTienda> log)
{
    public const string ConsultarStock = "consultar_stock";
    public const string ArmarPedido = "armar_pedido";
    public const int MaxLineas = 10, MaxCantidad = 20;

    private static JsonElement Esquema(object o) => JsonSerializer.SerializeToElement(o);

    public static readonly IReadOnlyList<Tool> Definiciones =
    [
        new()
        {
            Name = ConsultarStock,
            Description = "Consulta en la web, en este momento, el precio y el stock de un producto y de sus tallas. "
                + "Úsala antes de confirmar que algo está disponible, sobre todo si el cliente quiere comprar o pregunta por una talla. "
                + "El catálogo de las instrucciones puede tener hasta una hora de antigüedad.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["producto_id"] = Esquema(new { type = "integer", description = "El id del producto, tal como aparece en el catálogo: (id 123)" }),
                    ["talla"] = Esquema(new { type = "string", description = "Opcional: la talla por la que pregunta el cliente, por ejemplo M o XL" })
                },
                Required = ["producto_id"]
            }
        },
        new()
        {
            Name = ArmarPedido,
            Description = "Arma el resumen de un pedido con los precios actuales, el subtotal de cada producto y el total. "
                + "Úsala siempre que el cliente quiera saber cuánto pagaría por uno o varios productos: nunca sumes precios tú. "
                + "Si un producto tiene tallas, la talla es obligatoria.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["lineas"] = Esquema(new
                    {
                        type = "array",
                        description = $"Los productos del pedido, de 1 a {MaxLineas}",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                producto_id = new { type = "integer", description = "El id del producto en el catálogo" },
                                talla = new { type = "string", description = "La talla, si el producto tiene tallas" },
                                cantidad = new { type = "integer", description = $"De 1 a {MaxCantidad}" }
                            },
                            required = new[] { "producto_id", "cantidad" }
                        }
                    })
                },
                Required = ["lineas"]
            }
        }
    ];

    /// <summary>Ejecuta una herramienta. Devuelve el resultado en JSON, o un error que la IA puede explicar al cliente.</summary>
    public async Task<(string Contenido, bool EsError)> EjecutarAsync(
        string nombre, IReadOnlyDictionary<string, JsonElement> argumentos, CancellationToken ct)
    {
        var (contenido, error) = nombre switch
        {
            ConsultarStock => await ConsultarStockAsync(argumentos, ct),
            ArmarPedido => await ArmarPedidoAsync(argumentos, ct),
            _ => (null, "Esa herramienta no existe.")
        };
        log.LogInformation("Herramienta {Nombre}: {Resultado}", nombre, error is null ? "correcta" : "con error");
        return error is null ? (contenido!, false) : (error, true);
    }

    private async Task<(string?, string?)> ConsultarStockAsync(IReadOnlyDictionary<string, JsonElement> a, CancellationToken ct)
    {
        if (Entero(a, "producto_id") is not int id || id <= 0) return (null, "Falta un producto_id válido.");
        if (!TextoOpcional(a, "talla", out var talla)) return (null, "La talla debe ser un texto.");

        var (p, fuente) = await BuscarAsync(id, ct);
        if (p is null) return (null, $"No hay ningún producto con id {id} en el catálogo.");
        if (talla is not null && p.Tallas.Count > 0 && BuscarTalla(p, talla) is null)
            return (null, $"El producto {p.Nombre} no tiene la talla {talla}. Sus tallas son: {string.Join(", ", p.Tallas.Select(t => t.Nombre))}.");

        return (JsonSerializer.Serialize(new
        {
            producto = p.Nombre,
            disponible = p.Disponible,
            precio = p.Tallas.Count == 0 ? CatalogoTienda.Soles(p.Precio) : null,
            tallas = p.Tallas.Count == 0 ? null : p.Tallas
                .Where(t => talla is null || t == BuscarTalla(p, talla))
                .Select(t => new { talla = t.Nombre, precio = CatalogoTienda.Soles(t.Precio), disponible = t.Disponible }),
            enlace = p.Enlace,
            fuente
        }, Json), null);
    }

    private async Task<(string?, string?)> ArmarPedidoAsync(IReadOnlyDictionary<string, JsonElement> a, CancellationToken ct)
    {
        if (!a.TryGetValue("lineas", out var lineas) || lineas.ValueKind != JsonValueKind.Array)
            return (null, "Falta la lista de productos del pedido.");
        if (lineas.GetArrayLength() is 0 or > MaxLineas)
            return (null, $"El pedido debe tener de 1 a {MaxLineas} productos.");

        List<string> problemas = [];
        List<(Producto P, Talla? T, int Cantidad, decimal Precio)> pedido = [];
        var fuentes = new HashSet<string>();
        var n = 0;
        foreach (var l in lineas.EnumerateArray())
        {
            n++;
            if (l.ValueKind != JsonValueKind.Object) { problemas.Add($"Línea {n}: formato inválido."); continue; }
            var campos = l.EnumerateObject().ToDictionary(c => c.Name, c => c.Value);
            if (Entero(campos, "producto_id") is not int id || id <= 0) { problemas.Add($"Línea {n}: falta un producto_id válido."); continue; }
            if (Entero(campos, "cantidad") is not int cantidad || cantidad < 1 || cantidad > MaxCantidad)
            {
                problemas.Add($"Línea {n}: la cantidad debe ser de 1 a {MaxCantidad}.");
                continue;
            }
            if (!TextoOpcional(campos, "talla", out var nombreTalla)) { problemas.Add($"Línea {n}: la talla debe ser un texto."); continue; }

            var (p, fuente) = await BuscarAsync(id, ct);
            if (p is null) { problemas.Add($"Línea {n}: no hay ningún producto con id {id}."); continue; }
            fuentes.Add(fuente);

            Talla? talla = null;
            if (p.Tallas.Count > 0)
            {
                if (nombreTalla is null)
                {
                    problemas.Add($"Línea {n}: {p.Nombre} necesita talla ({string.Join(", ", p.Tallas.Select(t => t.Nombre))}).");
                    continue;
                }
                talla = BuscarTalla(p, nombreTalla);
                if (talla is null)
                {
                    problemas.Add($"Línea {n}: {p.Nombre} no tiene la talla {nombreTalla} ({string.Join(", ", p.Tallas.Select(t => t.Nombre))}).");
                    continue;
                }
            }

            if (!(talla?.Disponible ?? p.Disponible))
            {
                problemas.Add($"Línea {n}: {p.Nombre}{(talla is null ? "" : " talla " + talla.Nombre)} está agotado.");
                continue;
            }
            if ((talla is null ? p.Precio : talla.Precio) is not decimal precio)
            {
                problemas.Add($"Línea {n}: {p.Nombre} no tiene precio publicado; el precio se consulta con la tienda.");
                continue;
            }
            pedido.Add((p, talla, cantidad, precio));
        }

        if (problemas.Count > 0) return (null, "No se pudo armar el pedido:\n" + string.Join("\n", problemas));
        return (JsonSerializer.Serialize(new
        {
            lineas = pedido.Select(x => new
            {
                producto = x.P.Nombre,
                talla = x.T?.Nombre,
                cantidad = x.Cantidad,
                precio_unitario = CatalogoTienda.Soles(x.Precio),
                subtotal = CatalogoTienda.Soles(x.Precio * x.Cantidad),
                enlace = x.P.Enlace
            }),
            total = CatalogoTienda.Soles(pedido.Sum(x => x.Precio * x.Cantidad)),
            nota = "Total referencial, sin envío. El pedido, el pago y el envío los confirma una persona de la tienda.",
            fuente = string.Join("; ", fuentes)
        }, Json), null);
    }

    /// <summary>Consulta el producto en la web; si no responde, usa la copia del catálogo y lo dice.</summary>
    private async Task<(Producto?, string)> BuscarAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await catalogo.ConsultarAhoraAsync(id, ct), "web, en este momento");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "No se pudo consultar el producto {Id} en la web; se usa la copia del catálogo", id);
            var copia = (await catalogo.ObtenerAsync(ct)).FirstOrDefault(p => p.Id == id);
            return (copia, "copia del catálogo de hasta una hora: la web no respondió");
        }
    }

    private static Talla? BuscarTalla(Producto p, string talla) =>
        p.Tallas.FirstOrDefault(t => string.Equals(t.Nombre.Trim(), talla.Trim(), StringComparison.OrdinalIgnoreCase));

    private static int? Entero(IReadOnlyDictionary<string, JsonElement> a, string campo) =>
        a.TryGetValue(campo, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>Un texto opcional: falta o es nulo → null; si viene con otro tipo, es inválido.</summary>
    private static bool TextoOpcional(IReadOnlyDictionary<string, JsonElement> a, string campo, out string? valor)
    {
        valor = null;
        if (!a.TryGetValue(campo, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.String) return false;
        valor = string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString()!.Trim();
        return true;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
}
