using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia;

public enum ResultadoWebhook { Aceptado, FirmaInvalida, CuerpoInvalido }

/// <summary>PASO 1: recibe lo que envía Meta, comprueba que es auténtico, lo guarda y lo encola.</summary>
public sealed class WebhookWhatsApp(
    BaseDatos db, ColaMensajes cola, IOptions<OpcionesWhatsApp> opciones, ILogger<WebhookWhatsApp> log)
{
    public async Task<ResultadoWebhook> RecibirAsync(byte[] cuerpo, string? firma, CancellationToken ct)
    {
        if (!FirmaValida(cuerpo, firma, opciones.Value.SecretoApp))
        {
            log.LogWarning("Webhook rechazado: firma inválida");
            return ResultadoWebhook.FirmaInvalida;
        }

        JsonDocument json;
        try { json = JsonDocument.Parse(cuerpo); }
        catch (JsonException) { return ResultadoWebhook.CuerpoInvalido; }

        using (json)
        {
            // Estructura de Meta: entry[] -> changes[] -> value -> { metadata, messages[] o statuses[] }
            foreach (var entrada in Lista(json.RootElement, "entry"))
            foreach (var cambio in Lista(entrada, "changes"))
            {
                if (Texto(cambio, "field") != "messages" || !cambio.TryGetProperty("value", out var valor)) continue;
                if (!valor.TryGetProperty("metadata", out var meta)
                    || Texto(meta, "phone_number_id") != opciones.Value.IdNumeroTelefono) continue;

                foreach (var mensaje in Lista(valor, "messages")) await GuardarAsync(mensaje, ct);
                foreach (var estado in Lista(valor, "statuses"))
                    if (Texto(estado, "status") == "failed")
                        log.LogWarning("WhatsApp no entregó un mensaje: {Errores}",
                            string.Join("; ", Lista(estado, "errors").Select(e => $"{e.GetProperty("code")} {Texto(e, "title")}")));
            }
        }
        return ResultadoWebhook.Aceptado;
    }

    private async Task GuardarAsync(JsonElement m, CancellationToken ct)
    {
        var id = Texto(m, "id");
        var telefono = Texto(m, "from");
        var contacto = Texto(m, "from_user_id") ?? telefono;
        var tipo = Texto(m, "type");
        if (id is null || contacto is null || tipo is "reaction" or "system") return;

        // Meta puede entregar el mismo mensaje más de una vez.
        if (await db.Mensajes.AnyAsync(x => x.IdWhatsApp == id, ct)) return;

        var mensaje = new Mensaje
        {
            Contacto = contacto, Telefono = telefono, IdWhatsApp = id, EsDelCliente = true, Pendiente = true,
            Texto = tipo == "text" && m.TryGetProperty("text", out var t) ? Texto(t, "body") : null,
            FechaUtc = DateTime.UtcNow
        };
        db.Mensajes.Add(mensaje);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(mensaje).State = EntityState.Detached;
            // Dos entregas simultáneas: el índice único frena la segunda. Otro error se propaga (500) y Meta reintenta.
            if (await db.Mensajes.AnyAsync(x => x.IdWhatsApp == id, ct)) return;
            throw;
        }
        cola.Encolar(mensaje.Id);
    }

    /// <summary>Meta firma el cuerpo con tu App Secret (HMAC-SHA256). Sin esto, cualquiera podría inventar mensajes.</summary>
    public static bool FirmaValida(byte[] cuerpo, string? firma, string secreto) =>
        firma is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(firma), Encoding.UTF8.GetBytes(Firmar(cuerpo, secreto)));

    public static string Firmar(byte[] cuerpo, string secreto) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secreto), cuerpo));

    private static IEnumerable<JsonElement> Lista(JsonElement e, string nombre) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nombre, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray() : [];

    private static string? Texto(JsonElement e, string nombre) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nombre, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
