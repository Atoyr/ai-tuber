<#
.SYNOPSIS
  Read-only readiness probe for real-device validation (docs/device-validation.md).

.DESCRIPTION
  Checks what this Windows machine has for the Stage 0-4 rehearsal WITHOUT changing anything:
  - never calls an external service (only HTTP GET to 127.0.0.1 / localhost for VOICEVOX and PuruPuru),
  - never opens the memory database (opening it could migrate/expire records), never prints secrets
    (environment variables are reported as set/unset only), never plays audio, captures the screen,
    starts apps, registers tasks or writes files (unless -OutFile is given; it must not exist yet).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts/readiness-probe.ps1
  powershell -ExecutionPolicy Bypass -File scripts/readiness-probe.ps1 -OutFile $env:TEMP\aituber-readiness.json
#>
param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$OutFile
)

$ErrorActionPreference = 'Stop'
$results = New-Object System.Collections.Generic.List[object]
function Add-Result([string]$Area, [string]$Check, [string]$Status, [string]$Detail) {
    $results.Add([pscustomobject]@{ Area = $Area; Check = $Check; Status = $Status; Detail = $Detail })
}
function Get-Setting([string]$Name) {
    $v = [Environment]::GetEnvironmentVariable($Name, 'Process')
    # Match AppConfig: the launched process sees process environment only. Restart Orca after changing user variables.
    return $v
}
function Test-Loopback([string]$Url) {
    try { $u = [Uri]$Url; return $u.IsAbsoluteUri -and $u.Scheme -in @('http', 'https') -and !$u.UserInfo -and $u.Host -in @('127.0.0.1', 'localhost', '::1', '[::1]') } catch { return $false }
}
function Invoke-LocalGet([string]$Url) {
    # Recheck at the request boundary; never follow a redirect to an external service or print an HTTP body.
    if (-not (Test-Loopback $Url)) { return @{ Ok = $false; Body = 'non-loopback URL' } }
    $req = [System.Net.HttpWebRequest]::Create($Url)
    $req.Method = 'GET'; $req.Timeout = 2000; $req.ReadWriteTimeout = 2000; $req.Proxy = $null
    $req.AllowAutoRedirect = $false
    try {
        $resp = $req.GetResponse()
        $ok = [int]$resp.StatusCode -ge 200 -and [int]$resp.StatusCode -lt 300
        $resp.Close()
        return @{ Ok = $ok; Body = $(if ($ok) { 'HTTP success (body omitted)' } else { 'redirect or unsuccessful HTTP status' }) }
    } catch { return @{ Ok = $false; Body = $_.Exception.GetType().Name } }
}

# --- OS / toolchain ---
$os = [Environment]::OSVersion.Version
Add-Result 'os' 'Windows build' ($(if ($os.Build -ge 18362) { 'ok' } else { 'blocker' })) "build $($os.Build) (WGC capture needs >= 18362)"
try {
    $sdks = (& dotnet --list-sdks 2>$null) -join '; '
    Add-Result 'os' '.NET SDK' ($(if ($sdks -match '^10\.|; 10\.') { 'ok' } else { 'blocker' })) $sdks
} catch { Add-Result 'os' '.NET SDK' 'blocker' 'dotnet not found' }

# --- secrets / configuration (presence only) ---
$provider = Get-Setting 'LLM_PROVIDER'; if ([string]::IsNullOrEmpty($provider)) { $provider = 'claude' }
$knownProvider = $provider.ToLowerInvariant() -in @('claude', 'gemini', 'openai')
if (-not $knownProvider) { Add-Result 'llm' 'LLM_PROVIDER' 'blocker' 'unknown provider (value omitted)'; $provider = 'claude' }
$keyName = switch ($provider.ToLowerInvariant()) { 'gemini' { 'GEMINI_API_KEY' } 'openai' { 'OPENAI_API_KEY' } default { 'ANTHROPIC_API_KEY' } }
Add-Result 'llm' "LLM_PROVIDER" 'info' $provider
Add-Result 'llm' "$keyName (selected provider)" ($(if (Get-Setting $keyName) { 'ok' } else { 'blocker' })) ($(if (Get-Setting $keyName) { 'set' } else { 'unset' }))
foreach ($n in 'ANTHROPIC_API_KEY', 'GEMINI_API_KEY', 'OPENAI_API_KEY', 'YOUTUBE_API_KEY', 'X_ACCESS_TOKEN') {
    if ($n -ne $keyName) { Add-Result 'secrets' $n 'info' ($(if (Get-Setting $n) { 'set' } else { 'unset' })) }
}
foreach ($n in 'LLM_PRICE_INPUT_PER_MTOK', 'LLM_PRICE_OUTPUT_PER_MTOK', 'LLM_PRICING_FILE', 'LLM_BUDGET_COST', 'LLM_BUDGET_TOKENS') {
    Add-Result 'budget' $n 'info' ($(if (Get-Setting $n) { 'set' } else { 'unset (no cost estimate / alert)' }))
}
foreach ($n in 'TWEET_DRY_RUN', 'BLOG_DRY_RUN') {
    $v = Get-Setting $n
    if ([string]::IsNullOrEmpty($v) -or $v -ceq '1') { Add-Result 'safety' $n 'ok' 'dry-run' }
    elseif ($v -ceq '0') { Add-Result 'safety' $n 'blocker' 'PRODUCTION' }
    else { Add-Result 'safety' $n 'blocker' 'invalid (expected 0 or 1)' }
}
$lowLatency = Get-Setting 'LIVE_LOW_LATENCY_SPEECH'
Add-Result 'safety' 'LIVE_LOW_LATENCY_SPEECH' ($(if ($lowLatency -eq '1') { 'warn' } else { 'ok' })) ($(if ($lowLatency -eq '1') { 'low latency (spoken text cannot be retracted)' } else { 'full-text review before speech' }))

# --- persona (files only) ---
$personaDir = Get-Setting 'PERSONA_DIR'; if ([string]::IsNullOrEmpty($personaDir)) { $personaDir = 'personas/default' }
$personaPath = if ([IO.Path]::IsPathRooted($personaDir)) { $personaDir } else { Join-Path $RepoRoot $personaDir }
$slug = $null
if (Test-Path (Join-Path $personaPath 'persona.json')) {
    try { $slug = (Get-Content -Raw -Encoding UTF8 (Join-Path $personaPath 'persona.json') | ConvertFrom-Json).slug } catch { }
    $soul = Test-Path (Join-Path $personaPath 'soul.md'); $legacySoul = Test-Path (Join-Path $personaPath 'character.md')
    $isSample = (Resolve-Path $personaPath).Path -eq (Resolve-Path (Join-Path $RepoRoot 'personas/default')).Path
    Add-Result 'persona' 'PERSONA_DIR' ($(if ($isSample) { 'warn' } else { 'ok' })) ("slug=$slug" + $(if ($isSample) { ' (bundled sample, not the production persona)' } else { '' }))
    Add-Result 'persona' 'soul.md' ($(if ($soul) { 'ok' } elseif ($legacySoul) { 'warn' } else { 'blocker' })) ($(if ($soul) { 'present' } elseif ($legacySoul) { 'legacy character.md only' } else { 'missing' }))
    foreach ($m in 'live_system.md', 'game_system.md') {
        Add-Result 'persona' $m ($(if (Test-Path (Join-Path $personaPath $m)) { 'ok' } else { 'blocker' })) ($(if (Test-Path (Join-Path $personaPath $m)) { 'present' } else { 'missing' }))
    }
} else { Add-Result 'persona' 'PERSONA_DIR' 'blocker' "persona.json not found under $personaPath" }

# Never interpolate an unvalidated persona slug into filesystem paths or native task arguments.
if ($slug -and $slug -cnotmatch '\A[a-z0-9-]+\z') {
    Add-Result 'persona' 'slug' 'blocker' 'invalid slug (value omitted)'
    $slug = $null
}
# --- memory files (existence only; the database is NOT opened) ---
if ($slug) {
    $dataDir = Join-Path $RepoRoot (Join-Path 'data' $slug)
    $enc = Get-Setting 'MEMORY_DB_ENCRYPTION'
    if ($enc -ne '1' -and ((Get-Setting 'MEMORY_DB_KEY') -or (Get-Setting 'MEMORY_DB_KEY_FILE'))) {
        Add-Result 'memory' 'encryption configuration' 'blocker' 'key settings require MEMORY_DB_ENCRYPTION=1'
    }
    $plainDb = Test-Path (Join-Path $dataDir 'memory.sqlite3'); $encDb = Test-Path (Join-Path $dataDir 'memory.enc.sqlite3')
    Add-Result 'memory' 'database files' 'info' "plain=$plainDb encrypted=$encDb json=$(Test-Path (Join-Path $dataDir 'memory.json'))"
    $state = if ($enc -eq '1' -and -not $encDb -and $plainDb) { 'blocker' } elseif ($enc -ne '1' -and $encDb) { 'blocker' } else { 'ok' }
    Add-Result 'memory' 'MEMORY_DB_ENCRYPTION' $state ("encryption=" + $(if ($enc -eq '1') { 'on' } else { 'off (default)' }) + $(if ($state -eq 'blocker') { ' - mixed state: see docs/memory-encryption.md' } else { '' }))
    if ($enc -eq '1') {
        $keyFile = Get-Setting 'MEMORY_DB_KEY_FILE'
        if ([string]::IsNullOrEmpty($keyFile)) { $keyFile = Join-Path $env:LOCALAPPDATA "ai-tuber\keys\$slug.memory-key.json" }
        $hasKey = (Get-Setting 'MEMORY_DB_KEY') -or (Test-Path $keyFile)
        Add-Result 'memory' 'encryption key' ($(if ($hasKey) { 'ok' } else { 'blocker' })) ($(if ($hasKey) { 'available (not read)' } else { "missing: $keyFile" }))
    }
    $task = "AiTuber memory retention ($slug)"
    # Native arguments only; no shell interpretation of persona-controlled text.
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & schtasks.exe /Query /TN $task 2>$null | Out-Null } finally { $ErrorActionPreference = $previousPreference }
    Add-Result 'memory' 'retention schedule' 'info' ($(if ($LASTEXITCODE -eq 0) { "registered: $task" } else { 'not registered (optional; MemoryTool schedule)' }))
}

# --- local apps (loopback HTTP GET only) ---
$vvUrl = Get-Setting 'VOICEVOX_URL'; if ([string]::IsNullOrEmpty($vvUrl)) { $vvUrl = 'http://127.0.0.1:50021' }
if (Test-Loopback $vvUrl) {
    $r = Invoke-LocalGet ($vvUrl.TrimEnd('/') + '/version')
    Add-Result 'voicevox' 'engine /version' ($(if ($r.Ok) { 'ok' } else { 'blocker' })) ($(if ($r.Ok) { 'running (body omitted)' } else { "not reachable ($($r.Body))" }))
} else { Add-Result 'voicevox' 'engine /version' 'blocker' 'VOICEVOX_URL is not a loopback HTTP URL; not probed' }
$vvExe = Get-Setting 'VOICEVOX_EXE_PATH'
Add-Result 'voicevox' 'VOICEVOX_EXE_PATH' ($(if ($vvExe -and (Test-Path $vvExe)) { 'ok' } elseif ($vvExe) { 'blocker' } else { 'warn' })) ($(if ($vvExe) { "exists=$(Test-Path $vvExe)" } else { 'unset (Studio cannot start it)' }))
$ppUrl = Get-Setting 'PURUPURU_URL'; if ([string]::IsNullOrEmpty($ppUrl)) { $ppUrl = 'http://127.0.0.1:8223' }
if (Test-Loopback $ppUrl) {
    $r = Invoke-LocalGet ($ppUrl.TrimEnd('/') + '/')
    Add-Result 'purupuru' 'local server' ($(if ($r.Ok) { 'ok' } else { 'warn' })) ($(if ($r.Ok) { 'running' } else { "not reachable ($($r.Body))" }))
}
$ppPath = Get-Setting 'PURUPURU_PATH'
Add-Result 'purupuru' 'PURUPURU_PATH' ($(if ($ppPath -and (Test-Path $ppPath)) { 'ok' } elseif ($ppPath) { 'blocker' } else { 'warn' })) ($(if ($ppPath) { "exists=$(Test-Path $ppPath)" } else { 'unset' }))

# --- audio (device names only) ---
try {
    $devices = @(Get-CimInstance Win32_SoundDevice | Select-Object -ExpandProperty Name)
    $cable = $devices | Where-Object { $_ -match 'VB-Audio|CABLE' }
    Add-Result 'audio' 'VB-CABLE driver' ($(if ($cable) { 'ok' } else { 'blocker' })) ($(if ($cable) { ($cable -join ', ') } else { 'not installed (CABLE Input/Output required)' }))
    Add-Result 'audio' 'sound devices' 'info' "$($devices.Count) device(s)"
} catch { Add-Result 'audio' 'sound devices' 'warn' 'CIM query failed' }

# --- OBS / Studio ---
$obsInstalled = @("$env:ProgramFiles\obs-studio\bin\64bit\obs64.exe", "${env:ProgramFiles(x86)}\obs-studio\bin\64bit\obs64.exe") | Where-Object { $_ -and (Test-Path $_) }
Add-Result 'obs' 'OBS Studio' ($(if ($obsInstalled) { 'ok' } else { 'blocker' })) ($(if ($obsInstalled) { 'installed' + $(if (Get-Process obs64 -ErrorAction SilentlyContinue) { ', running' } else { ', not running' }) } else { 'not found in Program Files' }))
$port = Get-Setting 'STUDIO_PORT'; if ([string]::IsNullOrEmpty($port)) { $port = '5100' }
$portNumber = 0
if (-not [int]::TryParse($port, [ref]$portNumber) -or $portNumber -lt 1 -or $portNumber -gt 65535) {
    Add-Result 'studio' 'STUDIO_PORT' 'blocker' 'invalid TCP port'
} else {
    $tcp = New-Object System.Net.Sockets.TcpClient
    try { $inUse = $tcp.ConnectAsync('127.0.0.1', [int]$port).Wait(500) } catch { $inUse = $false } finally { $tcp.Dispose() }
    Add-Result 'studio' "port $port" 'info' ($(if ($inUse) { 'something is listening (Studio already running?)' } else { 'free' }))
}

# --- report ---
$results | Format-Table -AutoSize | Out-String -Width 220 | Write-Output
$summary = $results | Group-Object Status | ForEach-Object { "$($_.Name)=$($_.Count)" }
Write-Output ("Summary: " + ($summary -join ' '))
if ($OutFile) {
    if (Test-Path $OutFile) { throw "OutFile already exists; nothing was overwritten." }
    $results | ConvertTo-Json -Depth 3 | Out-File -FilePath $OutFile -Encoding utf8 -NoClobber
}
if ($results.Status -contains 'blocker') { exit 1 } else { exit 0 }
