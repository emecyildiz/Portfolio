param(
    [Parameter(Mandatory)][string]$BrowserTools,
    [string]$Image = 'emecworks-net10-rehearsal:csp-local'
)

$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
function D {
    $output = & docker @args
    if ($LASTEXITCODE) { throw "Local Docker operation failed: $($args[0])" }
    $output
}
if ((D context show).Trim() -ne 'desktop-linux') { throw 'Only local Docker Desktop is allowed' }
if ($Image -ne 'emecworks-net10-rehearsal:csp-local') { throw 'Only the isolated CSP candidate image is allowed' }
$browser = Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'
if (-not (Test-Path -LiteralPath $browser -PathType Leaf)) { throw 'Chrome is required' }
$playwright = Join-Path (Resolve-Path -LiteralPath $BrowserTools).ProviderPath 'node_modules\playwright-core'
if (-not (Test-Path -LiteralPath $playwright -PathType Container)) { throw 'A dedicated Playwright core installation is required' }
$name='emecworks-csp-'+[guid]::NewGuid().ToString('N').Substring(0,12)
$net="$name-net"; $bridge="$name-bridge"; $db="$name-db"; $web="$name-web"; $proxy="$name-proxy"
$networkCreated=$false; $bridgeCreated=$false; $dbCreated=$false; $webCreated=$false; $proxyCreated=$false
$password=[guid]::NewGuid().ToString('N')
$admin='CspFixture!1X'+[guid]::NewGuid().ToString('N')
$analytics=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$monitor=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
function Wait-Fixture([scriptblock]$check, [string]$service) {
    for($i=0; $i -lt 90; $i++){
        & $check *> $null
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Milliseconds 500
    }
    throw "$service fixture did not become ready"
}
try {
    $null = D network create --internal $net
    $networkCreated=$true
    if ((D network inspect --format '{{.Internal}}' $net) -ne 'true') { throw 'Fixture network must be internal' }
    $null = D run --pull never -d --name $db --network $net --network-alias db --tmpfs /var/lib/postgresql/data --env POSTGRES_USER=rehearsal --env POSTGRES_DB=csp_fixture --env "POSTGRES_PASSWORD=$password" postgres:15-alpine
    $dbCreated=$true
    Wait-Fixture { docker exec $db pg_isready -h 127.0.0.1 -U rehearsal -d csp_fixture } PostgreSQL
    $argsWeb=@('--pull','never','-d','--name',$web,'--network',$net,'--network-alias','web',
        '--env','ASPNETCORE_ENVIRONMENT=Production','--env','AllowedHosts=127.0.0.1;localhost',
        '--env',"ConnectionStrings__DefaultConnection=Host=db;Database=csp_fixture;Username=rehearsal;Password=$password",
        '--env','AdminPath=rehearsal-panel','--env','AdminEmail=admin@example.invalid','--env',"AdminPassword=$admin",
        '--env',"Privacy__AnalyticsHashKey=$analytics",'--env',"Monitoring__WeeklyReportToken=$monitor",
        '--env','TicketEmail__Enabled=false','--env','Turnstile__Enabled=true',
        '--env','Turnstile__ExpectedHostname=rehearsal.invalid','--env','Turnstile__SiteKey=fixture-only',
        '--env','Turnstile__SecretKey=fixture-only',
        '--env','Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning',
        '--tmpfs','/app/dataprotection-keys:uid=1654,gid=1654,mode=0700')
    $null = D run @argsWeb $Image
    $webCreated=$true
    try { Wait-Fixture { docker exec $web curl -fsS http://127.0.0.1:8080/health/ready } Web }
    catch { docker logs --tail 55 $web; throw }
    $null = D network create $bridge
    $bridgeCreated=$true
    $proxyFile=Join-Path $PSScriptRoot 'proxy.cjs'
    $null = D run --pull never -d --name $proxy --network $bridge -p '127.0.0.1::8080' --read-only --mount "type=bind,source=$proxyFile,target=/csp-proxy.cjs,readonly" node:22.23.4-alpine node /csp-proxy.cjs
    $proxyCreated=$true
    $null = D network connect $net $proxy
    $published=(D port $proxy '8080/tcp').Trim()
    if ($published -notmatch '^127\.0\.0\.1:\d{1,5}$') { throw 'Fixture port is not loopback-only' }
    $env:CSP_TEST_URL="http://$published"
    $env:CSP_TEST_ADMIN_PASSWORD=$admin
    $env:CSP_BROWSER_EXE=$browser
    $env:CSP_PLAYWRIGHT_PATH=$playwright
    Get-Content -LiteralPath (Join-Path $PSScriptRoot 'fixture.sql') -Raw |
        docker exec -i $db psql -X -v ON_ERROR_STOP=1 -U rehearsal -d csp_fixture
    if ($LASTEXITCODE) { throw 'The isolated fixture seed failed' }
    node (Join-Path $PSScriptRoot 'check.cjs')
    if ($LASTEXITCODE) { docker logs --tail 35 $web; throw 'Browser acceptance failed' }
} finally {
    if ($proxyCreated) { docker rm --force --volumes $proxy | Out-Null }
    if ($webCreated) { docker rm --force --volumes $web | Out-Null }
    if ($dbCreated) { docker rm --force --volumes $db | Out-Null }
    if ($networkCreated) { docker network rm $net | Out-Null }
    if ($bridgeCreated) { docker network rm $bridge | Out-Null }
}
