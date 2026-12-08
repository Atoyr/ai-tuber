param(
    [switch]$Open
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$pricingFile = Join-Path $projectRoot 'data/low-cost-pricing.json'
if (-not (Test-Path -LiteralPath $pricingFile -PathType Leaf)) {
    throw 'Missing data/low-cost-pricing.json. Check the official pricing and configure it.'
}
if ([string]::IsNullOrWhiteSpace($env:GEMINI_API_KEY)) {
    throw 'GEMINI_API_KEY is not configured.'
}

# This is a warning threshold, not an enforced spending cap. Update the local
# pricing file from the provider's current prices before each session.
$env:LLM_PRICE_INPUT_PER_MTOK = $null
$env:LLM_PRICE_OUTPUT_PER_MTOK = $null
$env:LLM_PRICE_CACHED_INPUT_PER_MTOK = $null
$env:LLM_PRICE_CURRENCY = $null
$env:LLM_PRICING_FILE = $pricingFile
$env:LLM_BUDGET_COST = '1'
$env:LLM_BUDGET_WARN_RATIO = '0.8'
$env:LLM_PROVIDER = 'gemini'
$env:GEMINI_MODEL = 'gemini-3.5-flash-lite'
Write-Host 'Check Studio settings: saved model/provider override environment variables.'
Write-Host 'Turn off free talk and set capture interval to 30 seconds in Studio.'
Write-Host 'The USD 1 budget is a warning only; it does not stop API calls.'
Push-Location $projectRoot
try {
    if ($Open) { dotnet run --project Studio -- --open }
    else { dotnet run --project Studio }
} finally {
    Pop-Location
}
