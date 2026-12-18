using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia;

public sealed class OpcionesPrivacidad
{
    /// <summary>Responsable del asistente (la tienda o su titular); aparece en la página pública /privacidad.</summary>
    public string Responsable { get; set; } = "";
    /// <summary>Correo público para consultas; aparece en la página /privacidad.</summary>
    public string Contacto { get; set; } = "";
    public int DiasConservacion { get; set; } = 30;

    public void Validar(bool esDesarrollo)
    {
        if (DiasConservacion < 1)
            throw new InvalidOperationException("Privacidad:DiasConservacion debe ser 1 o más.");
        if (!esDesarrollo && (Responsable == "" || Contacto == ""))
            throw new InvalidOperationException("Falta configurar: Privacidad:Responsable y Privacidad:Contacto");
    }
}

/// <summary>Borra los mensajes cuando vence el plazo que promete la página de privacidad.</summary>
public sealed class LimpiezaMensajes(
    IServiceScopeFactory ambitos, IOptions<OpcionesPrivacidad> opciones, ILogger<LimpiezaMensajes> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var reloj = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try
            {
                await BorrarAntiguosAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "No se pudieron borrar los mensajes antiguos"); // Se reintenta en la siguiente vuelta.
            }
        } while (await reloj.WaitForNextTickAsync(ct));
    }

    public async Task<int> BorrarAntiguosAsync(CancellationToken ct)
    {
        using var ambito = ambitos.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<BaseDatos>();
        var limite = DateTime.UtcNow.AddDays(-opciones.Value.DiasConservacion);
        return await db.Mensajes.Where(m => m.FechaUtc < limite).ExecuteDeleteAsync(ct);
    }
}

public static class PaginaPrivacidad
{
    public static string Crear(OpcionesPrivacidad o, bool usaIa)
    {
        var responsable = WebUtility.HtmlEncode(o.Responsable == "" ? "(sin configurar)" : o.Responsable);
        var contacto = WebUtility.HtmlEncode(o.Contacto == "" ? "(sin configurar)" : o.Contacto);
        var ia = usaIa
            ? "<li><b>Anthropic (Claude)</b>: recibe el texto de la conversación para redactar la respuesta.</li>"
            : "";
        return $$"""
            <!doctype html>
            <html lang="es">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Política de privacidad</title>
              <style>
                body { font: 17px/1.6 system-ui, sans-serif; max-width: 42rem; margin: 2rem auto; padding: 0 1rem; color: #1c2b33; background: #fff; }
                h1 { line-height: 1.2; }
                h2 { margin-top: 2rem; font-size: 1.2rem; }
              </style>
            </head>
            <body>
              <h1>Política de privacidad</h1>
              <p>Este asistente de WhatsApp responde consultas sobre los productos, precios, horario y forma de compra de
                 <b>Ortopedia Pazley Vida</b>. Responsable: {{responsable}}.
                 No reemplaza la consulta médica. <b>No envíes datos de tarjetas, contraseñas, documentos ni detalles de tu salud
                 que no sean necesarios para elegir un producto.</b></p>
              <h2>Qué datos se guardan</h2>
              <p>Tu número de teléfono o identificador de WhatsApp, el texto de los mensajes y su fecha.
                 De los audios, las imágenes y otros archivos solo se registra que llegó un mensaje, no su contenido.</p>
              <h2>Para qué se usan</h2>
              <p>Solo para responderte y mantener el hilo de la conversación. No se venden ni se usan para publicidad.
                 Los precios y la disponibilidad se toman de la tienda en línea, que no recibe tus mensajes.</p>
              <h2>Quién más los procesa</h2>
              <ul>
                <li><b>Meta (WhatsApp)</b>: transporta los mensajes.</li>
                <li><b>Microsoft Azure</b>: aloja el programa y su base de datos.</li>
                {{ia}}
              </ul>
              <h2>Cuánto tiempo se conservan</h2>
              <p>Los mensajes se borran automáticamente de la base de datos pasados {{o.DiasConservacion}} días.
                 Los proveedores anteriores aplican sus propios plazos.</p>
              <h2 id="borrar">Cómo borrar tus datos</h2>
              <p>Escribe <b>BORRAR MIS DATOS</b> en el chat. Se eliminará tu conversación de la base de datos de este asistente.</p>
              <h2>Contacto</h2>
              <p>Para consultas sobre tus datos: {{contacto}}</p>
            </body>
            </html>
            """;
    }
}
