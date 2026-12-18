#Requires -Version 7
<#
Publica el asistente en Azure App Service (Windows, plan gratuito F1). Se puede repetir para actualizarlo.

  az login
  .\publicar-azure.ps1 -Nombre asistente-pazley -Responsable "Tu nombre" -Contacto "correo-publico@ejemplo.com"

-Responsable y -Contacto se muestran en la página pública /privacidad.
-SoloPreparar compila y crea el paquete sin tocar Azure.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{1,40}[a-z0-9]$')][string]$Nombre,
    [Parameter(Mandatory)][string]$Responsable,
    [Parameter(Mandatory)][string]$Contacto,
    [string]$Region = 'eastus2',
    [switch]$SoloPreparar
)
$ErrorActionPreference = 'Stop'
$proyecto = Join-Path $PSScriptRoot 'src\AsistenteOrtopedia\AsistenteOrtopedia.csproj'
$salida = Join-Path $PSScriptRoot 'publicacion'
$paquete = Join-Path $PSScriptRoot 'publicacion.zip'
$grupo = "$Nombre-rg"; $plan = "$Nombre-plan"

function Invoke-Az {
    # Los valores de configuración pueden ser secretos: nunca se muestra la salida normal.
    & az @args --only-show-errors --output none
    if ($LASTEXITCODE -ne 0) { throw "Falló: az $($args[0..2] -join ' ')" }
}

# 1. Compilar. Incluye su propio .NET de 32 bits: el plan gratuito solo admite procesos de 32 bits.
Remove-Item $salida, $paquete -Recurse -Force -ErrorAction Ignore
dotnet publish $proyecto -c Release -r win-x86 --self-contained -o $salida --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'No se pudo compilar.' }
[IO.Compression.ZipFile]::CreateFromDirectory($salida, $paquete)
Write-Host "Paquete listo: $paquete"
if ($SoloPreparar) { return }

# 2. Leer las claves de los user-secrets de esta PC.
$id = ([xml](Get-Content $proyecto -Raw)).Project.PropertyGroup.UserSecretsId
$claves = Get-Content "$env:APPDATA\Microsoft\UserSecrets\$id\secrets.json" -Raw | ConvertFrom-Json -AsHashtable
$ajustes = [ordered]@{
    ConnectionStrings__BaseDatos = 'Data Source=%HOME%\data\asistente.db'
    Ia__Demo                     = 'true' # Respuestas por palabras clave. Para usar Claude, mira el README.
    Privacidad__Responsable      = $Responsable
    Privacidad__Contacto         = $Contacto
    WEBSITE_RUN_FROM_PACKAGE     = '1'
}
foreach ($n in 'IdNumeroTelefono', 'TokenAcceso', 'SecretoApp', 'TokenVerificacion') {
    if (-not $claves["WhatsApp:$n"]) { throw "Falta WhatsApp:$n en los user-secrets. Ejecuta guardar-claves.ps1." }
    $ajustes["WhatsApp__$n"] = $claves["WhatsApp:$n"]
}

# 3. Confirmar la cuenta antes de crear nada.
$cuenta = az account show --query name --output tsv --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Primero inicia sesión con: az login' }
Write-Host "Suscripción: $cuenta | Grupo: $grupo | Región: $Region | Plan: F1 (gratuito)"
if ((Read-Host 'Escribe SI para crear o actualizar la app') -cne 'SI') { return }

# 4. Crear lo que falte.
Invoke-Az group create --name $grupo --location $Region
if (-not (az appservice plan list --resource-group $grupo --query "[?name=='$plan'].name" --output tsv)) {
    Invoke-Az appservice plan create --name $plan --resource-group $grupo --location $Region --sku F1 --is-linux false
}
$nivel = az appservice plan show --name $plan --resource-group $grupo --query sku.tier --output tsv --only-show-errors
if ($nivel -ne 'Free') { throw "El plan $plan no es gratuito (nivel '$nivel'). No se publica nada." }
if (-not (az webapp list --resource-group $grupo --query "[?name=='$Nombre'].name" --output tsv)) {
    Invoke-Az webapp create --name $Nombre --resource-group $grupo --plan $plan
}
Invoke-Az webapp update --name $Nombre --resource-group $grupo --https-only true
Invoke-Az webapp config set --name $Nombre --resource-group $grupo --min-tls-version 1.2 --ftps-state Disabled
Invoke-Az webapp log config --name $Nombre --resource-group $grupo --application-logging filesystem --level information

# 5. Las claves van en un archivo temporal para que no aparezcan en la línea de comandos.
$temporal = New-TemporaryFile
try {
    $ajustes.GetEnumerator() | ForEach-Object { @{ name = $_.Key; value = $_.Value; slotSetting = $false } } |
        ConvertTo-Json | Set-Content $temporal
    Invoke-Az webapp config appsettings set --name $Nombre --resource-group $grupo --settings "@$temporal"
}
finally { Remove-Item $temporal -Force }

# 6. Publicar y comprobar.
Invoke-Az webapp deploy --name $Nombre --resource-group $grupo --src-path $paquete --type zip
$servidor = az webapp show --name $Nombre --resource-group $grupo --query defaultHostName --output tsv
for ($i = 0; $i -lt 20; $i++) {
    $r = Invoke-WebRequest "https://$servidor/salud" -SkipHttpErrorCheck -TimeoutSec 30 -ErrorAction Ignore
    if ($r.StatusCode -eq 200) {
        Write-Host "`nPublicado y respondiendo." -ForegroundColor Green
        Write-Host "Webhook para Meta:      https://$servidor/webhook"
        Write-Host "Política de privacidad: https://$servidor/privacidad"
        return
    }
    Start-Sleep 6
}
Write-Host "Se publicó, pero no responde. Mira el registro: az webapp log tail --name $Nombre --resource-group $grupo" -ForegroundColor Yellow
exit 1
