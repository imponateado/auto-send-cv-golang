# Sobe a API no Windows: usa o .NET SDK 10 e o Go instalados (ou baixa portáteis em .tools\),
# compila, sobe o servidor e abre o navegador. Chamado por "dois cliques aqui.cmd".
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # a barra de progresso deixa o download muito mais lento no PowerShell 5.1
Set-Location $PSScriptRoot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

if (-not (Test-Path .env)) {
    Copy-Item .env.example .env
    Write-Host 'Criei o .env a partir do .env.example. Preencha as chaves (OPENAI_API_HOST, OPENAI_API_MODEL, OPENAI_API_KEY...), salve e feche o Bloco de Notas para continuar.' -ForegroundColor Yellow
    Start-Process notepad .env -Wait
}
New-Item -ItemType Directory -Force .tools | Out-Null

# .NET SDK 10 do sistema; senão, um portátil.
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet -or -not ((& $dotnet --list-sdks) -match '^10\.')) {
    $dotnet = "$PSScriptRoot\.tools\dotnet\dotnet.exe"
    if (-not (Test-Path $dotnet)) {
        Write-Host '.NET SDK 10 não encontrado. Baixando (uns 300 MB, só na primeira vez)...'
        Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile .tools\dotnet-install.ps1 -UseBasicParsing
        & .tools\dotnet-install.ps1 -Channel 10.0 -InstallDir .tools\dotnet -NoPath
        if (-not (Test-Path $dotnet)) { throw 'Falha ao baixar o .NET SDK.' }
    }
    $env:DOTNET_ROOT = "$PSScriptRoot\.tools\dotnet" # é onde o AutoSendCv.exe procura o runtime
}

# Go do sistema; senão, um portátil na versão pedida pelo go.mod. Só a ponte do WhatsApp precisa dele.
if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
    if (-not (Test-Path .tools\go\bin\go.exe)) {
        $version = (Select-String -Path whatsapp-bridge\go.mod -Pattern '^go (\S+)').Matches[0].Groups[1].Value
        $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }
        $zip = "go$version.windows-$arch.zip"
        Write-Host "Go não encontrado. Baixando $zip (uns 70 MB, só na primeira vez)..."
        Invoke-WebRequest "https://go.dev/dl/$zip" -OutFile ".tools\$zip" -UseBasicParsing
        tar -xf ".tools\$zip" -C .tools # bem mais rápido que Expand-Archive; o tar vem no Windows 10+
        if ($LASTEXITCODE -ne 0) { throw "Falha ao extrair $zip." }
        Remove-Item ".tools\$zip"
    }
    $env:PATH = "$PSScriptRoot\.tools\go\bin;$env:PATH"
}

Write-Host 'Compilando...'
& $dotnet publish src\AutoSendCv -c Release -o publish -nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Falha ao compilar.' }

# Mesma precedência do servidor: PORT do ambiente, depois a do .env, depois 8080.
$m = Select-String -Path .env -Pattern '^\s*PORT\s*=\s*"?(\d+)' | Select-Object -First 1
$port = if ($env:PORT) { $env:PORT } elseif ($m) { $m.Matches[0].Groups[1].Value } else { '8080' }
$url = "http://localhost:$port"

Write-Host "Subindo a API em $url (feche esta janela ou aperte Ctrl+C para parar)" -ForegroundColor Green
$server = Start-Process .\publish\AutoSendCv.exe -WorkingDirectory $PSScriptRoot -NoNewWindow -PassThru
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
