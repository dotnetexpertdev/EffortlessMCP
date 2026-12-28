# Starts EffortlessMCP on this computer and opens it in the browser. Close the window or press Ctrl+C to stop it. Your data is kept.
param([int]$Port = 7400, [string[]]$LocalApi = @(), [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'; $home2 = Join-Path $env:LOCALAPPDATA 'EffortlessMCP'; $keys = Join-Path $home2 'keys'; $exe = Join-Path $PSScriptRoot 'src\EffortlessMCP\bin\Debug\net10.0\effortlessmcp.exe'
$open = {
    # The link signs the browser in. It works once, only on this computer, and for two minutes.
    param($u, $file, $tries) for ($i = 0; $i -lt $tries; $i++) {
        try { if ((Invoke-WebRequest "$u/health/ready" -UseBasicParsing -TimeoutSec 2).Content -ne 'ready') { throw 'not yet' } } catch { if ($i -lt $tries - 1) { Start-Sleep 1 }; continue }
        $t = "$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())-$([guid]::NewGuid().ToString('N'))"; $h = New-Object Security.Cryptography.HMACSHA256 (, [Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($file).Trim()))
        $code = "$t-$(-join ($h.ComputeHash([Text.Encoding]::UTF8.GetBytes("effortlessmcp-open|$t")) | ForEach-Object { $_.ToString('x2') }))"; Start-Process "$u/signin?handler=Open&code=$code"; return $true }
    return $false
}
if ((Test-Path "$keys\operator.txt") -and -not $NoBrowser -and (& $open "http://127.0.0.1:$Port" "$keys\operator.txt" 1)) { Write-Host 'EffortlessMCP is running already. It opens in your browser.'; return }
Write-Host 'Building EffortlessMCP...'; dotnet build "$PSScriptRoot\src\EffortlessMCP" -v q --nologo; if ($LASTEXITCODE -ne 0) { throw 'The build failed. If EffortlessMCP is running already, close its window first.' }
function Invoke-Docker { $ErrorActionPreference = 'Continue'; $o = & docker @args 2>$null; if ($LASTEXITCODE -ne 0) { throw "Docker could not do: $($args[0]). Is Docker Desktop running?" }; $o }
$null = New-Item -ItemType Directory -Force $home2
if (-not (Test-Path "$keys\operator.txt")) { & $exe keys init $keys; if ($LASTEXITCODE -ne 0) { throw 'The keys could not be made.' } }
foreach ($n in 'db.txt', 'app.txt') { if (-not (Test-Path "$home2\$n")) { [IO.File]::WriteAllText("$home2\$n", [guid]::NewGuid().ToString('N')) } }
$db = [IO.File]::ReadAllText("$home2\db.txt"); $app = [IO.File]::ReadAllText("$home2\app.txt")
if (-not (Invoke-Docker ps -aq --filter 'name=^effortlessmcp-db$')) { $null = Invoke-Docker run -d --name effortlessmcp-db -v effortlessmcp-data:/var/lib/postgresql -e "POSTGRES_PASSWORD=$db" -p 127.0.0.1:7656:5432 postgres:18 } else { $null = Invoke-Docker start effortlessmcp-db }
$ready = $false; for ($i = 0; $i -lt 60 -and -not $ready; $i++) { try { $null = Invoke-Docker exec effortlessmcp-db pg_isready -q -h 127.0.0.1 -U postgres; $ready = $true } catch { Start-Sleep 1 } }
if (-not $ready) { throw 'The database did not start.' }
$env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:EFFORTLESSMCP_DATABASE = "Host=127.0.0.1;Port=7656;Username=postgres;Password=$db;Database=postgres"
& $exe migrate --app-password-file "$home2\app.txt"; if ($LASTEXITCODE -ne 0) { throw 'The database could not be prepared.' }
$env:EFFORTLESSMCP_DATABASE = "Host=127.0.0.1;Port=7656;Username=effortlessmcp_app;Password=$app;Database=postgres"; $env:EFFORTLESSMCP_KEY_SERVICE = "file:$keys\vault.key"; $env:EFFORTLESSMCP_SIGNING_KEY_FILE = "$keys\signing.pem"; $env:EFFORTLESSMCP_KEY_SET_FILE = "$keys\keyset.jws"; $env:EFFORTLESSMCP_TRUST_ROOT = "$keys\root.pub"
$env:EFFORTLESSMCP_BOOTSTRAP_SECRET_FILE = "$keys\operator.txt"; $env:EFFORTLESSMCP_PUBLIC_URL = "http://127.0.0.1:$Port"; $env:EFFORTLESSMCP_DATA = "$home2\data"; if ($LocalApi) { $env:EFFORTLESSMCP_FIXTURE = (($LocalApi -join ' ') -split '[ ,]+' | Where-Object { $_ } | ForEach-Object { "127.0.0.1:$_" }) -join ';' }
Write-Host "`n  KEEP THIS WINDOW OPEN while you use EffortlessMCP. Close it to stop.`n`n  If the browser does not open: http://127.0.0.1:$Port/start`n  Password, if you are asked:   $([IO.File]::ReadAllText("$keys\operator.txt"))`n" -ForegroundColor Green
if (-not $NoBrowser) { $null = Start-Job $open -ArgumentList $env:EFFORTLESSMCP_PUBLIC_URL, "$keys\operator.txt", 60 }
& $exe serve --mode hosted --surface all --port $Port
