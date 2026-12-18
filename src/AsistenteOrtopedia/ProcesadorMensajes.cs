using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AsistenteOrtopedia;

/// <summary>Cola en memoria con los Id de los mensajes por responder. El contenido está en la base de datos.</summary>
public sealed class ColaMensajes
{
    private readonly Channel<int> _canal = Channel.CreateUnbounded<int>();
    public void Encolar(int idMensaje) => _canal.Writer.TryWrite(idMensaje);
    public IAsyncEnumerable<int> LeerAsync(CancellationToken ct) => _canal.Reader.ReadAllAsync(ct);
}

/// <summary>PASO 2: en segundo plano, toma cada mensaje, pide la respuesta a la IA y la envía por WhatsApp.</summary>
public sealed class ProcesadorMensajes(
    ColaMensajes cola, IServiceScopeFactory ambitos, IOptions<OpcionesIa> ia, IOptions<OpcionesTienda> tienda,
    ILogger<ProcesadorMensajes> log) : BackgroundService
{
    private const int MensajesDeContexto = 20;
    /// <summary>La página /privacidad promete esta orden: si la cambias, cambia también la página.</summary>
    private const string OrdenBorrar = "borrar mis datos";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await RetomarPendientesAsync(ct);
        await foreach (var id in cola.LeerAsync(ct))
        {
            try
            {
                await ProcesarAsync(id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "No se pudo responder el mensaje {Id}", id);
            }
        }
    }

    private async Task RetomarPendientesAsync(CancellationToken ct)
    {
        using var ambito = ambitos.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<BaseDatos>();
        // Pasadas 24 h desde el último mensaje del cliente, WhatsApp solo admite plantillas aprobadas.
        var limite = DateTime.UtcNow.AddHours(-24);
        foreach (var id in await db.Mensajes.Where(m => m.Pendiente && m.FechaUtc > limite)
                     .OrderBy(m => m.Id).Select(m => m.Id).ToListAsync(ct))
            cola.Encolar(id);
    }

    private async Task ProcesarAsync(int id, CancellationToken ct)
    {
        using var ambito = ambitos.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<BaseDatos>();
        var whatsApp = ambito.ServiceProvider.GetRequiredService<IClienteWhatsApp>();
        var agente = ambito.ServiceProvider.GetRequiredService<IAgenteIa>();

        var mensaje = await db.Mensajes.FirstOrDefaultAsync(m => m.Id == id && m.Pendiente, ct);
        if (mensaje is null) return;
        var destino = new Destino(mensaje.Telefono, mensaje.Contacto);

        try
        {
            await whatsApp.MarcarLeidoAsync(mensaje.IdWhatsApp!, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "No se pudo marcar el mensaje {Id} como leído", id); // No impide responder.
        }

        if (mensaje.Texto?.Trim(' ', '.', '\n').Equals(OrdenBorrar, StringComparison.OrdinalIgnoreCase) == true)
        {
            // Se borra todo salvo lo que el cliente escribió después de pedirlo y sigue sin responder.
            await db.Mensajes.Where(m => m.Contacto == mensaje.Contacto && (m.Id <= mensaje.Id || !m.Pendiente))
                .ExecuteDeleteAsync(ct);
            await whatsApp.EnviarTextoAsync(destino, "Listo: borré tu conversación de mi base de datos.", ct); // No se guarda.
            return;
        }

        var respuesta = await ObtenerRespuestaAsync(db, agente, mensaje, ct);

        // Se marca antes de enviar: es preferible perder una respuesta que enviarla dos veces.
        mensaje.Pendiente = false;
        await db.SaveChangesAsync(ct);

        foreach (var parte in respuesta.Chunk(ClienteCloudApi.MaxCaracteres).Select(c => new string(c)))
        {
            var idWhatsApp = await whatsApp.EnviarTextoAsync(destino, parte, ct);
            db.Mensajes.Add(new Mensaje
            {
                Contacto = mensaje.Contacto, Telefono = mensaje.Telefono, IdWhatsApp = idWhatsApp,
                Texto = parte, FechaUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<string> ObtenerRespuestaAsync(BaseDatos db, IAgenteIa agente, Mensaje mensaje, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mensaje.Texto))
            return "Por ahora solo puedo leer mensajes de texto. ¿Me escribes tu consulta?";

        if (await SuperaLimiteAsync(db, mensaje, ct))
        {
            log.LogWarning("Límite de mensajes superado por {Contacto}", mensaje.Contacto);
            return $"Recibí muchos mensajes en poco tiempo y no puedo responder más por ahora. Si es urgente, {tienda.Value.Derivacion}.";
        }

        var anteriores = await db.Mensajes.AsNoTracking()
            .Where(m => m.Contacto == mensaje.Contacto && m.Id != mensaje.Id && !m.Pendiente && m.Texto != null)
            .OrderByDescending(m => m.Id).Take(MensajesDeContexto).ToListAsync(ct);
        anteriores.Reverse();
        // La conversación que se envía al modelo debe empezar por el cliente y terminar en el mensaje actual.
        var turnos = anteriores.SkipWhile(m => !m.EsDelCliente).Append(mensaje)
            .Select(m => new Turno(m.EsDelCliente, m.Texto!)).ToList();

        try
        {
            return await agente.ResponderAsync(turnos, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Falló la IA al responder el mensaje {Id}", mensaje.Id);
            return "Tuve un problema técnico y no pude responderte. Inténtalo de nuevo en unos minutos, por favor.";
        }
    }

    /// <summary>Cuenta los mensajes del cliente (incluido el actual) y los de todos en el día: limita el abuso y el gasto.</summary>
    private async Task<bool> SuperaLimiteAsync(BaseDatos db, Mensaje mensaje, CancellationToken ct)
    {
        var o = ia.Value;
        var hora = mensaje.FechaUtc.AddHours(-1);
        var dia = mensaje.FechaUtc.AddDays(-1);
        var delCliente = db.Mensajes.Where(m => m.EsDelCliente && m.Id <= mensaje.Id);
        return await delCliente.CountAsync(m => m.Contacto == mensaje.Contacto && m.FechaUtc > hora, ct) > o.LimiteHora
            || await delCliente.CountAsync(m => m.Contacto == mensaje.Contacto && m.FechaUtc > dia, ct) > o.LimiteDia
            || await delCliente.CountAsync(m => m.FechaUtc > dia, ct) > o.LimiteTotalDia;
    }
}
