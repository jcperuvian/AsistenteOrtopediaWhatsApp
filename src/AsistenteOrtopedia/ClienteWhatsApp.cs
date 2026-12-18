using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace AsistenteOrtopedia;

public sealed record Destino(string? Telefono, string IdUsuario);

public interface IClienteWhatsApp
{
    /// <summary>Envía el texto y devuelve el id (wamid) que asigna Meta.</summary>
    Task<string> EnviarTextoAsync(Destino destino, string texto, CancellationToken ct);
    /// <summary>Pone los checks azules y muestra "escribiendo...".</summary>
    Task MarcarLeidoAsync(string idWhatsApp, CancellationToken ct);
}

/// <summary>PASO 3: llama a WhatsApp Cloud API (POST /{phone-number-id}/messages).</summary>
public sealed class ClienteCloudApi(HttpClient http, IOptions<OpcionesWhatsApp> opciones) : IClienteWhatsApp
{
    public const int MaxCaracteres = 4096;

    public async Task<string> EnviarTextoAsync(Destino destino, string texto, CancellationToken ct)
    {
        var carga = new Dictionary<string, object>
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["type"] = "text",
            ["text"] = new { body = texto }
        };
        // Con teléfono se usa "to"; si el usuario lo ocultó, se usa "recipient" con su BSUID.
        if (destino.Telefono is not null) carga["to"] = destino.Telefono;
        else carga["recipient"] = destino.IdUsuario;

        using var json = JsonDocument.Parse(await PublicarAsync(carga, ct));
        return json.RootElement.GetProperty("messages")[0].GetProperty("id").GetString()!;
    }

    public Task MarcarLeidoAsync(string idWhatsApp, CancellationToken ct) => PublicarAsync(new
    {
        messaging_product = "whatsapp",
        status = "read",
        message_id = idWhatsApp,
        typing_indicator = new { type = "text" }
    }, ct);

    private async Task<string> PublicarAsync(object carga, CancellationToken ct)
    {
        var o = opciones.Value;
        using var solicitud = new HttpRequestMessage(
            HttpMethod.Post, $"https://graph.facebook.com/{o.VersionApi}/{o.IdNumeroTelefono}/messages")
        {
            Content = JsonContent.Create(carga)
        };
        solicitud.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.TokenAcceso);

        using var respuesta = await http.SendAsync(solicitud, ct);
        var cuerpo = await respuesta.Content.ReadAsStringAsync(ct);
        // El cuerpo del error trae el código de Meta, imprescindible para diagnosticar.
        return respuesta.IsSuccessStatusCode
            ? cuerpo
            : throw new HttpRequestException($"WhatsApp Cloud API respondió {(int)respuesta.StatusCode}: {cuerpo}");
    }
}

/// <summary>Sustituto local para /simulador: guarda las respuestas en memoria en lugar de enviarlas.</summary>
public sealed class ClienteSimulado : IClienteWhatsApp
{
    public ConcurrentQueue<string> Enviados { get; } = new();

    public Task<string> EnviarTextoAsync(Destino destino, string texto, CancellationToken ct)
    {
        Enviados.Enqueue(texto);
        return Task.FromResult("wamid.SIMULADO-" + Guid.NewGuid());
    }

    public Task MarcarLeidoAsync(string idWhatsApp, CancellationToken ct) => Task.CompletedTask;
}
