# Asistente de WhatsApp de Ortopedia Pazley Vida

Asistente con IA generativa para **Ortopedia Pazley Vida**, integrado con **WhatsApp Cloud API** (la API oficial de Meta),
en ASP.NET Core 10. Responde sobre productos, precios, tallas, disponibilidad, horario, dirección y cómo comprar, con el
catálogo real de la tienda en línea.

```
WhatsApp → Meta → POST /webhook → valida firma → guarda en SQLite → cola
                                                                     ↓
WhatsApp ← Meta ← Cloud API ← respuesta ← Claude ← catálogo (Store API de pazleyvida.com, solo lectura)
                                              ⇅
                         consultar_stock · armar_pedido (backend)
```

La web no se modifica: el catálogo se lee de la Store API pública de WooCommerce (`/wp-json/wc/store/v1/products`),
la misma que ve cualquier visitante. Se guarda en memoria una hora (`Tienda:MinutosCatalogo`); si la web no responde,
se sigue usando la última copia.

## Qué muestra este proyecto

- **Caso real**: asistente para una tienda de productos ortopédicos; está desplegado en Azure App Service y conectado a WhatsApp con el número de prueba de Meta.
- **WhatsApp Cloud API**: webhook de verificación y recepción, envío de respuestas y manejo de reintentos y duplicados de Meta.
- **Integración con un sistema existente sin modificarlo**: lee el catálogo (66 productos con tallas, precios y stock) de la API pública de WooCommerce, con caché y respaldo si la web no responde.
- **Function calling**: la IA pide al backend `consultar_stock` (precio y stock al momento) y `armar_pedido` (total calculado por el backend, no por el modelo); cada argumento se valida.
- **Diseño del asistente**: instrucciones de sistema, derivación a una persona, formato adaptado a WhatsApp, caché de prompts para bajar costos y modo de respaldo por palabras clave sin IA.
- **Control de abuso y costos**: límites de mensajes por usuario (por hora y por día) y un tope diario global.
- **Seguridad**: firma HMAC-SHA256 del webhook (`X-Hub-Signature-256`) con comparación en tiempo constante, claves fuera del código (user-secrets en local, ajustes de App Service en Azure), sin tokens en los logs.
- **Protección de datos**: página `/privacidad`, borrado automático de mensajes antiguos y comando «BORRAR MIS DATOS».
- **Pruebas automáticas** (xUnit) del webhook, la firma, los límites, el agente, la lectura del catálogo, las herramientas y la privacidad.

**Tecnologías:** C# · ASP.NET Core 10 · Entity Framework Core + SQLite · SDK oficial de Anthropic (Claude Haiku) · WhatsApp Cloud API · WooCommerce Store API · Azure App Service · xUnit

## Probarlo sin cuentas ni costo

```powershell
dotnet run --project src/AsistenteOrtopedia
```

Abre http://localhost:5153/simulador. En este modo no se llama ni a Meta ni a la IA: las respuestas salen de
palabras clave (horario, dirección, cómo comprar) y de una búsqueda por nombre en el catálogo real. El resto (firma,
base de datos, cola, lectura del catálogo) es el código real.

Pruebas automáticas: `dotnet test`

## El código, en orden de lectura

| Archivo | Qué hace |
|---|---|
| `Program.cs` | Arranque y endpoints |
| `WebhookWhatsApp.cs` | Paso 1: valida la firma, descarta duplicados, guarda y encola |
| `ProcesadorMensajes.cs` | Paso 2: en segundo plano, aplica los límites y pide la respuesta a la IA con el contexto del chat |
| `CatalogoTienda.cs` | Lee productos, tallas, precios y stock de la web y los convierte en texto para la IA |
| `AgenteIa.cs` | Datos de la tienda, instrucciones del asistente, llamada a Claude con herramientas y modo demo |
| `Herramientas.cs` | Las herramientas que la IA puede pedir (function calling) y la validación de sus argumentos |
| `ClienteWhatsApp.cs` | Paso 3: envía la respuesta por Cloud API |
| `Simulador.cs` | Página de prueba local |
| `Privacidad.cs` | Página `/privacidad` y borrado de mensajes antiguos |

## Usar Claude

Desde `src/AsistenteOrtopedia`, con una clave de https://platform.claude.com (tiene costo por uso):

```powershell
$env:ANTHROPIC_API_KEY = "..."
dotnet run --Ia:Demo=false
```

El modelo por defecto es Claude Haiku 5.5, el mismo del chat de la web; se cambia en `Ia:Modelo`. Las instrucciones y el
catálogo van en caché de prompt, así que los mensajes siguientes los leen a una décima parte del precio. Los mensajes del
cliente se envían a la API de Anthropic.

Qué hace el asistente cuando no puede resolver algo (pedidos, pagos, envíos, reclamos) se define en `Tienda:Derivacion`.
Por defecto pide llamar al +51 979 345 232 o ir a la tienda; ajústalo según el número que use el asistente.

## Conectar un número real de WhatsApp

1. En https://developers.facebook.com crea una app de tipo empresa y añade el producto **WhatsApp**.
   Meta te da un número de prueba; agrega tu celular como destinatario permitido.
2. Guarda las credenciales fuera del código, en los user-secrets de tu PC:

   ```powershell
   .\guardar-claves.ps1   # pide el token de acceso y la clave secreta de la app, sin mostrarlos
   .\guardar-claves.ps1 -SoloToken   # cambia solo el token, por ejemplo si caducó
   .\guardar-claves.ps1 -SoloClaude  # guarda la clave de la API de Claude, para copiarla a Azure
   cd src/AsistenteOrtopedia
   dotnet user-secrets set "WhatsApp:IdNumeroTelefono" "<Phone number ID>"
   dotnet user-secrets set "WhatsApp:TokenVerificacion" "<un texto que inventes>"
   ```

3. Publica la app en Azure (siguiente sección). Para una prueba corta también sirve tu PC con un túnel:
   `dotnet run -- --WhatsApp:Simulado=false` y `cloudflared tunnel --url http://localhost:5153`.
4. En el panel de Meta, configura el webhook con `https://<tu-dirección>/webhook` y el mismo token de verificación,
   y suscríbete al campo **messages**.
5. Escribe al número de prueba desde tu celular.

El token temporal del panel caduca; para uso continuo crea uno de usuario del sistema.

Mientras la app de Meta esté sin publicar, el panel avisa de que solo entrega webhooks de prueba.

## Publicar en Azure

Necesitas una cuenta de Azure, [Azure CLI](https://learn.microsoft.com/cli/azure/) y PowerShell 7:

```powershell
az login
.\publicar-azure.ps1 -Nombre <nombre-único> -Responsable "<tu nombre>" -Contacto "<correo público>"
```

El script muestra la suscripción y pide confirmación antes de crear nada. Crea un grupo de recursos con una App Service
Windows en el plan gratuito F1, copia las claves desde tus user-secrets y comprueba que la app responda. Repítelo para
actualizarla. `-Responsable` y `-Contacto` se ven en `/privacidad`.

- **Respuestas**: empieza con palabras clave, sin costo de IA. Para usar Claude, añade en Azure los ajustes
  `ANTHROPIC_API_KEY` y `Ia__Demo=false`. Volver a ejecutar el script lo devuelve a palabras clave.
- **Plan gratuito**: 60 minutos de CPU al día, y la app se duerme sin uso. El primer mensaje tarda más; si Meta no
  recibe respuesta a tiempo, reintenta, y los duplicados se descartan.
- **Borrar todo**: `az group delete --name <nombre-único>-rg`.

## Decisiones

- **Responder 200 antes de llamar a la IA**: si el webhook tarda, Meta reintenta y habría duplicados.
- **Id de WhatsApp único en la base de datos**: un mismo mensaje no se contesta dos veces.
- **Mensajes pendientes guardados**: si el servidor se reinicia, se retoman.
- **Catálogo en las instrucciones, no en una herramienta**: con unos 70 productos cabe entero, la IA compara mejor y el
  caché de prompt lo abarata. Si el catálogo crece mucho, convendría una herramienta de búsqueda.
- **Herramientas para lo que debe ser exacto** (function calling, en `Herramientas.cs`):
  - `consultar_stock` consulta en la web, en ese momento, el precio y el stock de un producto y sus tallas, porque el
    catálogo de las instrucciones puede tener hasta una hora. Si la web no responde, usa la copia y se lo dice a la IA.
  - `armar_pedido` arma el resumen con subtotales y total. **La IA no suma precios**: el total sale del backend, que
    además rechaza tallas inexistentes o agotadas, productos sin precio y cantidades fuera de 1 a 20.
  - Los argumentos los escribe el modelo, así que se validan como cualquier entrada externa; los errores vuelven como
    `tool_result` con `is_error`, para que la IA se los explique al cliente. Como mucho 4 vueltas por mensaje.
- **Límites por cliente**: 15 mensajes por hora y 40 por día por cliente, y 1500 al día en total (`Ia:LimiteHora`,
  `Ia:LimiteDia`, `Ia:LimiteTotalDia`). Pasado el límite se responde un aviso fijo, sin llamar a la IA.
- **Usuarios sin número visible**: se responde a su identificador (BSUID) cuando ocultan el teléfono.
- **SQLite sin WAL y con espera**: en App Service el disco es de red y el modo WAL no es fiable. Sin él, escribir a la vez
  fallaba con `database is locked` bajo carga; cada conexión espera ahora su turno.

## Límites de esta versión

- No consulta el estado de los pedidos ni confirma compras: deriva a una persona de la tienda.
- No pasa la conversación a una persona dentro del mismo chat.
- Los mensajes se guardan sin cifrado propio y se envían a la IA tal como se reciben. Se borran a los 30 días
  (`Privacidad:DiasConservacion`) o cuando el cliente escribe «BORRAR MIS DATOS».
- Una sola instancia: SQLite y la cola en memoria no permiten repartir la carga entre varios servidores.
- Atiende los mensajes de uno en uno.
- Solo texto: sin botones, plantillas ni derivación a un asesor.
