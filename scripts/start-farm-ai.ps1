param(
    [Parameter(Mandatory = $true)][string]$ModelDirectory,
    [switch]$Install,
    [switch]$Vision,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$model = 'Qwen3-4B-Instruct-2507-Q4_K_M.gguf'
$aliasName = 'potofu-local'
if ($Vision) {
    $model = 'Qwen3VL-4B-Instruct-Q4_K_M.gguf'
    $projector = 'mmproj-Qwen3VL-4B-Instruct-Q8_0.gguf'
    $aliasName = 'potofu-vision'
}
$version = 'b13171'
$archive = "llama-$version-bin-win-vulkan-x64.zip"
$bin = Join-Path $ModelDirectory "llama-$version"

function Get-VerifiedFarmArtifact([string]$Url, [string]$File, [string]$Digest) {
    if (!(Test-Path -LiteralPath $File)) {
        & curl.exe --fail --location --proto '=https' --retry 2 --output "$File.part" $Url
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath "$File.part").Hash -ne $Digest) {
            throw "Download or SHA256 verification failed for $File"
        }
        Move-Item -LiteralPath "$File.part" -Destination $File
    } elseif ((Get-FileHash -LiteralPath $File).Hash -ne $Digest) {
        throw "SHA256 mismatch for $File"
    }
}

if ($Install) {
    if (!(Test-Path -LiteralPath $ModelDirectory)) {
        New-Item -ItemType Directory -Path $ModelDirectory | Out-Null
    }
    Get-VerifiedFarmArtifact "https://github.com/ggml-org/llama.cpp/releases/download/$version/$archive" (Join-Path $ModelDirectory $archive) '71436f810fce3195ce5f90603184cc14da31f5401c60d1624ef8c723ff74a0cd'
    if ($Vision) {
        $url = 'https://huggingface.co/Qwen/Qwen3-VL-4B-Instruct-GGUF/resolve/1cd86afb9a95c410a6038ab3b40d8b578c892266'
        Get-VerifiedFarmArtifact "$url/$model" (Join-Path $ModelDirectory $model) '66358cb18bb6b3b1b6675aa412c7a88ef01d228f481184d13668e5201c730a0a'
        Get-VerifiedFarmArtifact "$url/$projector" (Join-Path $ModelDirectory $projector) '30ba2c7dd3127a4561b6cba9d13d0f711c91bdb38742e2f56d73c8cb596bd06d'
    } else {
        Get-VerifiedFarmArtifact "https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/$model" (Join-Path $ModelDirectory $model) '3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597'
    }
    if (!(Test-Path -LiteralPath $bin)) {
        Expand-Archive -LiteralPath (Join-Path $ModelDirectory $archive) -DestinationPath $bin
    }
}
$exe = (Resolve-Path -LiteralPath (Join-Path $bin 'llama-server.exe')).Path
$weights = (Resolve-Path -LiteralPath (Join-Path $ModelDirectory $model)).Path
if ($Vision) { $mmproj = (Resolve-Path -LiteralPath (Join-Path $ModelDirectory $projector)).Path }
$oldKey = $env:LLAMA_API_KEY
$server = $null
Push-Location $root
try {
    if (!$NoBuild) {
        dotnet build Studio -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Studio build failed' }
    }
    $env:LLAMA_API_KEY = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    $argsList = @('--model', ('"' + $weights + '"'), '--host', '127.0.0.1', '--port', '5118',
        '--alias', $aliasName, '--ctx-size', '8192', '--parallel', '1', '--gpu-layers', '99',
        '--offline', '--no-webui', '--no-agent', '--no-ui-mcp-proxy', '--reasoning', 'off')
    if ($Vision) { $argsList += @('--mmproj', ('"' + $mmproj + '"'), '--image-max-tokens', '512', '--no-slots') }
    $server = Start-Process -FilePath $exe -WorkingDirectory $bin -ArgumentList $argsList -PassThru -WindowStyle Hidden
    for ($i = 0; $i -lt 90; $i++) {
        if ($server.HasExited) { throw 'Local AI server stopped. Check port 5118 and GPU drivers.' }
        try {
            $models = Invoke-RestMethod 'http://127.0.0.1:5118/v1/models' -TimeoutSec 2 -MaximumRedirection 0 -Headers @{Authorization="Bearer $env:LLAMA_API_KEY"}
            if ($models.data.id -contains $aliasName) { break }
        } catch { }
        Start-Sleep -Milliseconds 1000
    }
    if ($i -ge 90) { throw "Timed out waiting for $aliasName" }
    $studioArgs = @()
    if ($Vision) { $studioArgs += '--local-vision' }
    dotnet Studio/bin/Release/net10.0-windows10.0.19041.0/Medoz.Studio.dll @studioArgs
} finally {
    if ($server -and !$server.HasExited) { Stop-Process -InputObject $server }
    $env:LLAMA_API_KEY = $oldKey
    Pop-Location
}
