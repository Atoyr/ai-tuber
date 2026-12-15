// Isolate probe functions through the PowerShell AST. Only a temporary loopback HTTP server is contacted.
const assert = require('node:assert/strict');
const http = require('node:http');
const path = require('node:path');
const { spawn } = require('node:child_process');
let redirected = 0;
const server = http.createServer((req, res) => {
  if (req.url === '/redirect') { res.writeHead(302, { Location: '/must-not-follow' }); res.end(); }
  else if (req.url === '/must-not-follow') { redirected++; res.end('unexpected'); }
  else { res.end('private-body-must-not-be-printed'); }
});
server.listen(0, '127.0.0.1', async () => {
  try {
    const script = path.join(__dirname, 'readiness-probe.ps1').replaceAll("'", "''");
    const port = server.address().port;
    const ps = `
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile('${script}', [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Probe syntax errors' }
$ast.FindAll({ param($a) $a -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -in @('Test-Loopback','Invoke-LocalGet','Get-Setting') }, $true) | ForEach-Object { . ([scriptblock]::Create($_.Extent.Text)) }
foreach ($url in @('https://example.com/', 'file://localhost/test', 'http://user:pass@localhost/', 'not a URL')) {
  if (Test-Loopback $url) { throw 'Unsafe URL accepted' }
}
if (-not (Test-Loopback 'http://127.0.0.1:${port}/')) { throw 'Loopback rejected' }
$ok = Invoke-LocalGet 'http://127.0.0.1:${port}/'
if (-not $ok.Ok -or $ok.Body.Contains('private-body')) { throw 'Response body leaked' }
$redirect = Invoke-LocalGet 'http://127.0.0.1:${port}/redirect'
if ($redirect.Ok) { throw 'Redirect accepted' }
$unsafe = Invoke-LocalGet 'file://localhost/test'
if ($unsafe.Ok) { throw 'Request boundary accepted unsafe URL' }
Write-Output 'Probe safety checks passed: URL validation, body omission, redirect refusal, request boundary.'
`;
    const child = spawn('powershell', ['-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(ps, 'utf16le').toString('base64')], { windowsHide: true });
    let stdout = '', stderr = '';
    child.stdout.on('data', b => { stdout += b; }); child.stderr.on('data', b => { stderr += b; });
    const exit = await new Promise((resolve, reject) => { child.on('error', reject); child.on('exit', resolve); });
    assert.equal(exit, 0, stderr);
    assert.equal(redirected, 0, 'Probe followed a redirect');
    assert.ok(!stdout.includes('private-body'));
    process.stdout.write(stdout);
  } catch (error) { console.error(error.message); process.exitCode = 1; }
  finally { server.close(); }
});
