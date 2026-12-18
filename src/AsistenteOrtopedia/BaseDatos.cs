using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AsistenteOrtopedia;

public class Mensaje
{
    public int Id { get; set; }
    /// <summary>Identifica la conversación: BSUID del usuario o, si no viene, su teléfono.</summary>
    public required string Contacto { get; set; }
    /// <summary>Puede faltar: WhatsApp permite ocultar el número a quien usa username.</summary>
    public string? Telefono { get; set; }
    /// <summary>Id que asigna Meta (wamid). Es único, y así un reintento no se procesa dos veces.</summary>
    public string? IdWhatsApp { get; set; }
    public bool EsDelCliente { get; set; }
    /// <summary>null cuando llega algo que no es texto (audio, imagen...).</summary>
    public string? Texto { get; set; }
    public DateTime FechaUtc { get; set; }
    /// <summary>Recibido pero aún sin responder. Si el servidor se reinicia, se retoma.</summary>
    public bool Pendiente { get; set; }
}

public class BaseDatos(DbContextOptions<BaseDatos> opciones) : DbContext(opciones)
{
    public DbSet<Mensaje> Mensajes => Set<Mensaje>();

    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<Mensaje>().HasIndex(x => x.IdWhatsApp).IsUnique();
        m.Entity<Mensaje>().HasIndex(x => x.Contacto);
    }
}

/// <summary>
/// SQLite admite un solo escritor a la vez. Con esto, cada conexión espera su turno hasta 10 s;
/// sin esto, recibir y responder a la vez puede fallar con "database is locked" y perder un mensaje.
/// </summary>
public sealed class EsperarTurno : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection conexion, ConnectionEndEventData datos)
    {
        using var orden = conexion.CreateCommand();
        orden.CommandText = "PRAGMA busy_timeout=10000";
        orden.ExecuteNonQuery();
    }

    public override Task ConnectionOpenedAsync(DbConnection conexion, ConnectionEndEventData datos, CancellationToken ct = default)
    {
        ConnectionOpened(conexion, datos); // SQLite es local: no hay nada que esperar de forma asíncrona.
        return Task.CompletedTask;
    }
}
