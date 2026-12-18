using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia;

/// <summary>Página de prueba local. Arma un webhook igual al de Meta, lo firma y lo pasa por el mismo código real.</summary>
public static class Simulador
{
    public sealed record Entrada(string Texto);

    public static void Mapear(WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/simulador"));
        app.MapGet("/simulador", () => Results.Content(Pagina, "text/html; charset=utf-8"));
        app.MapGet("/simulador/mensajes", (int desde, ClienteSimulado c) => c.Enviados.Skip(desde));
        app.MapPost("/simulador/mensajes", async (
            Entrada e, WebhookWhatsApp webhook, IOptions<OpcionesWhatsApp> o, CancellationToken ct) =>
        {
            var cuerpo = CrearWebhook("wamid.PRUEBA-" + Guid.NewGuid(), e.Texto, o.Value.IdNumeroTelefono, telefono: "51900000000");
            await webhook.RecibirAsync(cuerpo, WebhookWhatsApp.Firmar(cuerpo, o.Value.SecretoApp), ct);
            return Results.Accepted();
        });
    }

    public static byte[] CrearWebhook(string id, string texto, string idNumero, string? telefono, string? bsuid = null)
    {
        var mensaje = new Dictionary<string, object> { ["id"] = id, ["type"] = "text", ["text"] = new { body = texto } };
        if (telefono is not null) mensaje["from"] = telefono;
        if (bsuid is not null) mensaje["from_user_id"] = bsuid;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "whatsapp_business_account",
            entry = new[]
            {
                new
                {
                    id = "0",
                    changes = new[]
                    {
                        new
                        {
                            field = "messages",
                            value = new
                            {
                                messaging_product = "whatsapp",
                                metadata = new { phone_number_id = idNumero },
                                messages = new[] { mensaje }
                            }
                        }
                    }
                }
            }
        });
    }

    private const string Pagina = """
        <!doctype html>
        <html lang="es">
        <meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Simulador · Ortopedia Pazley Vida</title>
        <style>
          * { box-sizing: border-box }
          body { margin: 0; font: 16px/1.4 system-ui, sans-serif; background: #e9e2d8; color: #1c1c1c }
          main { max-width: 520px; height: 100dvh; margin: auto; display: flex; flex-direction: column; background: #f6f1ea }
          header { padding: 14px 16px; background: #8b1a2b; color: #fff }
          header small { display: block; opacity: .85 }
          #chat { flex: 1; overflow-y: auto; padding: 16px; display: flex; flex-direction: column; gap: 8px }
          .m { max-width: 82%; padding: 8px 12px; border-radius: 10px; white-space: pre-wrap; overflow-wrap: anywhere; background: #fff }
          .yo { align-self: flex-end; background: #d5f2cd }
          form { display: flex; gap: 8px; padding: 12px }
          input { flex: 1; min-width: 0; padding: 12px; font: inherit; border: 1px solid #aaa; border-radius: 8px }
          button { padding: 0 18px; font: inherit; border: 0; border-radius: 8px; background: #8b1a2b; color: #fff; cursor: pointer }
        </style>
        <main>
          <header><b>Ortopedia Pazley Vida</b><small>Simulador local: no envía nada a WhatsApp</small></header>
          <div id="chat" aria-live="polite"></div>
          <form><input aria-label="Mensaje" placeholder="Escribe un mensaje" autocomplete="off" required autofocus><button>Enviar</button></form>
        </main>
        <script>
          const chat = document.querySelector('#chat'), campo = document.querySelector('input');
          let vistos = 0;
          function mostrar(texto, yo) {
            const d = document.createElement('div');
            d.className = yo ? 'm yo' : 'm';
            // textContent evita inyectar HTML; después se marca la *negrita* de WhatsApp.
            texto.split(/(\*[^*\n]+\*)/).forEach(p => {
              const n = document.createElement(/^\*[^*]+\*$/.test(p) ? 'b' : 'span');
              n.textContent = n.tagName === 'B' ? p.slice(1, -1) : p;
              d.append(n);
            });
            chat.append(d); chat.scrollTop = chat.scrollHeight;
          }
          document.querySelector('form').onsubmit = async e => {
            e.preventDefault();
            const texto = campo.value.trim();
            if (!texto) return;
            campo.value = ''; mostrar(texto, true);
            const r = await fetch('/simulador/mensajes', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ texto }) }).catch(() => null);
            if (!r?.ok) mostrar('No se pudo enviar. ¿Sigue encendido el servidor?', false);
          };
          (async function consultar() {
            try {
              const nuevos = await (await fetch('/simulador/mensajes?desde=' + vistos)).json();
              vistos += nuevos.length; nuevos.forEach(t => mostrar(t, false));
            } catch { }
            setTimeout(consultar, 700);
          })();
        </script>
        </html>
        """;
}
