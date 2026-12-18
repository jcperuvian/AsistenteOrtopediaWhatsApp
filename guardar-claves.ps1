# Guarda las claves de Meta en los user-secrets de .NET (fuera del código). No las muestra en pantalla.
# -SoloToken cambia el token de acceso y conserva la clave secreta.
# -SoloClaude guarda solo la clave de la API de Claude.
param([string]$Prefijo = 'WhatsApp', [switch]$SoloToken, [switch]$SoloClaude)
$proyecto = Join-Path $PSScriptRoot 'src\AsistenteOrtopedia'

function Read-Clave([string]$Texto, [string]$Patron) {
    while ($true) {
        $segura = Read-Host $Texto -AsSecureString
        $clave = ([Net.NetworkCredential]::new('', $segura)).Password.Trim()
        if ($clave -match $Patron) { return $clave }
        Write-Host 'Eso no parece la clave correcta. Cópiala de nuevo.' -ForegroundColor Yellow
    }
}

if ($SoloClaude) {
    $claude = Read-Clave 'Pega la clave de la API de Claude y pulsa Enter' '^sk-ant-api[A-Za-z0-9_-]{50,}$'
    $nombre = if ($Prefijo -eq 'WhatsApp') { 'ANTHROPIC_API_KEY' } else { "${Prefijo}:ANTHROPIC_API_KEY" }
    dotnet user-secrets set $nombre $claude --project $proyecto | Out-Null
    if ($LASTEXITCODE -eq 0) { Write-Host 'Listo: quedó guardada.' -ForegroundColor Green; exit 0 }
    Write-Host 'No se pudo guardar la clave.' -ForegroundColor Red; exit 1
}

$token = Read-Clave '1) Pega el token de acceso y pulsa Enter' '^EAA[A-Za-z0-9]{50,}$'
if (-not $SoloToken) { $secreto = Read-Clave '2) Pega la clave secreta de la app y pulsa Enter' '^[0-9a-f]{32}$' }

dotnet user-secrets set "${Prefijo}:TokenAcceso" $token --project $proyecto | Out-Null
if ($LASTEXITCODE -eq 0 -and -not $SoloToken) { dotnet user-secrets set "${Prefijo}:SecretoApp" $secreto --project $proyecto | Out-Null }
if ($LASTEXITCODE -eq 0) { Write-Host 'Listo: quedó guardado.' -ForegroundColor Green }
else { Write-Host 'No se pudieron guardar las claves.' -ForegroundColor Red; exit 1 }
