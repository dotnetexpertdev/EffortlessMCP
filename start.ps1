# Starts MCPOnce on this computer and opens it in the browser. Close the window or press Ctrl+C to stop it. Your data is kept.
# -LocalApi 5000 also allows an API on this computer: http://127.0.0.1:5000. Several: -LocalApi 5000,5001
param([int]$Port = 7400, [string[]]$LocalApi = @(), [switch]$NoBrowser)
$ErrorActionPreference = 'Stop'; $home2 = Join-Path $env:LOCALAPPDATA 'MCPOnce'; $keys = Join-Path $home2 'keys'; $exe = Join-Path $PSScriptRoot 'src\MCPOnce\bin\Debug\net10.0\mcponce.exe'
if (-not (Test-Path $exe)) { Write-Host 'Building MCPOnce for the first time...'; dotnet build "$PSScriptRoot\src\MCPOnce" -v q --nologo; if ($LASTEXITCODE -ne 0) { throw 'The build failed.' } }
function Invoke-Docker { $ErrorActionPreference = 'Continue'; $o = & docker @args 2>$null; if ($LASTEXITCODE -ne 0) { throw "Docker could not do: $($args[0]). Is Docker Desktop running?" }; $o }
$null = New-Item -ItemType Directory -Force $home2
if (-not (Test-Path "$keys\operator.txt")) { & $exe keys init $keys; if ($LASTEXITCODE -ne 0) { throw 'The keys could not be made.' } }
foreach ($n in 'db.txt', 'app.txt') { if (-not (Test-Path "$home2\$n")) { [IO.File]::WriteAllText("$home2\$n", [guid]::NewGuid().ToString('N')) } }
$db = [IO.File]::ReadAllText("$home2\db.txt"); $app = [IO.File]::ReadAllText("$home2\app.txt")
if (-not (Invoke-Docker ps -aq --filter 'name=^mcponce-db$')) { $null = Invoke-Docker run -d --name mcponce-db -v mcponce-data:/var/lib/postgresql -e "POSTGRES_PASSWORD=$db" -p 127.0.0.1:7656:5432 postgres:18 } else { $null = Invoke-Docker start mcponce-db }
$ready = $false; for ($i = 0; $i -lt 60 -and -not $ready; $i++) { try { $null = Invoke-Docker exec mcponce-db pg_isready -q -h 127.0.0.1 -U postgres; $ready = $true } catch { Start-Sleep 1 } }
if (-not $ready) { throw 'The database did not start.' }
$env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:MCPONCE_DATABASE = "Host=127.0.0.1;Port=7656;Username=postgres;Password=$db;Database=postgres"
& $exe migrate --app-password-file "$home2\app.txt"; if ($LASTEXITCODE -ne 0) { throw 'The database could not be prepared.' }
$env:MCPONCE_DATABASE = "Host=127.0.0.1;Port=7656;Username=mcponce_app;Password=$app;Database=postgres"; $env:MCPONCE_KEY_SERVICE = "file:$keys\vault.key"; $env:MCPONCE_SIGNING_KEY_FILE = "$keys\signing.pem"; $env:MCPONCE_KEY_SET_FILE = "$keys\keyset.jws"; $env:MCPONCE_TRUST_ROOT = "$keys\root.pub"
$env:MCPONCE_BOOTSTRAP_SECRET_FILE = "$keys\operator.txt"; $env:MCPONCE_PUBLIC_URL = "http://127.0.0.1:$Port"; $env:MCPONCE_DATA = "$home2\data"; if ($LocalApi) { $env:MCPONCE_FIXTURE = (($LocalApi -join ' ') -split '[ ,]+' | Where-Object { $_ } | ForEach-Object { "127.0.0.1:$_" }) -join ';' }
Write-Host "`n  MCPOnce:  http://127.0.0.1:$Port/start`n  Password: $([IO.File]::ReadAllText("$keys\operator.txt"))`n`n  Keep this window open.`n" -ForegroundColor Green
if (-not $NoBrowser) { $null = Start-Job { param($u) for ($i = 0; $i -lt 60; $i++) { try { $null = Invoke-WebRequest "$u/health/ready" -UseBasicParsing -TimeoutSec 2; Start-Process "$u/start"; break } catch { Start-Sleep 1 } } } -ArgumentList $env:MCPONCE_PUBLIC_URL }
& $exe serve --mode hosted --surface all --port $Port
