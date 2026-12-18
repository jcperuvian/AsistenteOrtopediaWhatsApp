namespace AsistenteOrtopedia;

public sealed class OpcionesWhatsApp
{
    /// <summary>true = no llama a Meta; se usa con la página /simulador.</summary>
    public bool Simulado { get; set; }
    public string VersionApi { get; set; } = "v26.0";
    /// <summary>"Phone number ID" del panel de Meta (no es el número de teléfono).</summary>
    public string IdNumeroTelefono { get; set; } = "";
    public string TokenAcceso { get; set; } = "";
    /// <summary>"App secret": con él se comprueba que el webhook viene de Meta.</summary>
    public string SecretoApp { get; set; } = "";
    /// <summary>Texto que inventas tú y copias en el panel de Meta al registrar el webhook.</summary>
    public string TokenVerificacion { get; set; } = "";

    /// <summary>Falla al arrancar con un mensaje claro, en lugar de hacerlo a mitad de una conversación.</summary>
    public void Validar(bool esDesarrollo)
    {
        if (Simulado && !esDesarrollo)
            throw new InvalidOperationException("WhatsApp:Simulado solo se permite en Development.");

        (string Nombre, string Valor)[] requeridos = Simulado
            ? [(nameof(SecretoApp), SecretoApp), (nameof(IdNumeroTelefono), IdNumeroTelefono)]
            : [(nameof(SecretoApp), SecretoApp), (nameof(IdNumeroTelefono), IdNumeroTelefono),
               (nameof(TokenAcceso), TokenAcceso), (nameof(TokenVerificacion), TokenVerificacion)];
        var faltan = requeridos.Where(x => x.Valor == "").Select(x => "WhatsApp:" + x.Nombre).ToList();
        if (faltan.Count > 0)
            throw new InvalidOperationException("Falta configurar: " + string.Join(", ", faltan));
    }
}

public sealed class OpcionesIa
{
    /// <summary>true = respuestas por palabras clave, sin llamar a ningún modelo.</summary>
    public bool Demo { get; set; }
    public string Modelo { get; set; } = "claude-haiku-5-5";
    /// <summary>Mensajes que se atienden por cliente en una hora y en un día; los demás reciben un aviso fijo.</summary>
    public int LimiteHora { get; set; } = 15;
    public int LimiteDia { get; set; } = 40;
    /// <summary>Tope de mensajes de todos los clientes en un día: limita el gasto si alguien abusa.</summary>
    public int LimiteTotalDia { get; set; } = 1500;
}

public sealed class OpcionesTienda
{
    /// <summary>Web de WooCommerce de la que se lee el catálogo (solo lectura, por la Store API pública).</summary>
    public string UrlWeb { get; set; } = "https://pazleyvida.com";
    /// <summary>Qué decir cuando el asistente no puede resolver algo y hace falta una persona.</summary>
    public string Derivacion { get; set; } =
        "llama al +51 979 345 232 o visítanos en la tienda, y una persona del equipo te atenderá";
    public int MinutosCatalogo { get; set; } = 60;
}
