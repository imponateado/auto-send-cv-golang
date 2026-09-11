# Sobe a API no Windows: usa o Go instalado (ou baixa um portátil em .tools\),
# compila, sobe o servidor e abre o navegador. Chamado por "dois cliques aqui.cmd".
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # a barra de progresso deixa o download muito mais lento no PowerShell 5.1
Set-Location $PSScriptRoot

if (-not (Test-Path .env)) {
    Copy-Item .env.example .env
    Write-Host 'Criei o .env a partir do .env.example. Preencha as chaves (GEMINI_API_KEY, DEEPSEEK_API_KEY...), salve e feche o Bloco de Notas para continuar.' -ForegroundColor Yellow
    Start-Process notepad .env -Wait
}

# Go do sistema; senão, o portátil de uma execução anterior.
$go = (Get-Command go -ErrorAction SilentlyContinue).Source
if (-not $go -and (Test-Path .tools\go\bin\go.exe)) { $go = "$PSScriptRoot\.tools\go\bin\go.exe" }

# Sem Go e sem binário pronto: baixa o Go na versão pedida pelo go.mod.
if (-not $go -and -not (Test-Path api.exe)) {
    $version = (Select-String -Path go.mod -Pattern '^go (\S+)').Matches[0].Groups[1].Value
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }
    $zip = "go$version.windows-$arch.zip"
    Write-Host "Go não encontrado. Baixando $zip (uns 70 MB, só na primeira vez)..."
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    New-Item -ItemType Directory -Force .tools | Out-Null
    Invoke-WebRequest "https://go.dev/dl/$zip" -OutFile ".tools\$zip" -UseBasicParsing
    tar -xf ".tools\$zip" -C .tools # bem mais rápido que Expand-Archive; o tar vem no Windows 10+
    if ($LASTEXITCODE -ne 0) { throw "Falha ao extrair $zip." }
    Remove-Item ".tools\$zip"
    $go = "$PSScriptRoot\.tools\go\bin\go.exe"
}

if ($go) {
    Write-Host 'Compilando...'
    & $go build -o api.exe ./cmd/server
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao compilar.' }
}

# Mesma precedência do servidor: PORT do ambiente, depois a do .env, depois 8080.
$m = Select-String -Path .env -Pattern '^\s*PORT\s*=\s*"?(\d+)' | Select-Object -First 1
$port = if ($env:PORT) { $env:PORT } elseif ($m) { $m.Matches[0].Groups[1].Value } else { '8080' }
$url = "http://localhost:$port"

Write-Host "Subindo a API em $url (feche esta janela ou aperte Ctrl+C para parar)" -ForegroundColor Green
$server = Start-Process .\api.exe -WorkingDirectory $PSScriptRoot -NoNewWindow -PassThru
$null = $server.Handle # sem tocar no Handle, o ExitCode vem vazio depois do WaitForExit

# Espera o servidor responder antes de abrir o navegador.
for ($i = 0; $i -lt 60 -and -not $server.HasExited; $i++) {
    try {
        Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 1 | Out-Null
        Start-Process $url
        break
    } catch { Start-Sleep -Milliseconds 500 }
}

$server.WaitForExit()
exit $server.ExitCode
