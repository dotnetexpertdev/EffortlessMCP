# Starts EffortlessMCP from the source code and opens it in the browser. Close the window or press Ctrl+C to stop it. Your data is kept.
# The database is the PostgreSQL 18 server in src\EffortlessMCP\appsettings.Development.json (ConnectionStrings:Database), with a role that may create roles.
# With -Docker it is a container instead, and the settings file is not used for the database.
param([int]$Port = 7400, [string[]]$LocalApi = @(), [switch]$NoBrowser, [switch]$Docker)
$ErrorActionPreference = 'Stop'; $home2 = Join-Path $env:LOCALAPPDATA 'EffortlessMCP'; $exe = Join-Path $PSScriptRoot 'src\EffortlessMCP\bin\Debug\net10.0\effortlessmcp.exe'
Write-Host 'Building EffortlessMCP...'; dotnet build "$PSScriptRoot\src\EffortlessMCP" -v q --nologo; if ($LASTEXITCODE -ne 0) { throw 'The build failed. If EffortlessMCP is running already, close its window first.' }
if ($Docker) {
    function Invoke-Docker { $ErrorActionPreference = 'Continue'; $o = & docker @args 2>$null; if ($LASTEXITCODE -ne 0) { throw "Docker could not do: $($args[0]). Is Docker Desktop running?" }; $o }
    $null = New-Item -ItemType Directory -Force $home2; if (-not (Test-Path "$home2\db.txt")) { [IO.File]::WriteAllText("$home2\db.txt", [guid]::NewGuid().ToString('N')) }; $db = [IO.File]::ReadAllText("$home2\db.txt")
    if (-not (Invoke-Docker ps -aq --filter 'name=^effortlessmcp-db$')) { $null = Invoke-Docker run -d --name effortlessmcp-db -v effortlessmcp-data:/var/lib/postgresql -e "POSTGRES_PASSWORD=$db" -p 127.0.0.1:7656:5432 postgres:18 } else { $null = Invoke-Docker start effortlessmcp-db }
    $env:EFFORTLESSMCP_DATABASE = "Host=127.0.0.1;Port=7656;Username=postgres;Password=$db;Database=postgres"
}
# The program makes the keys, prepares the database, serves, and opens the browser signed in.
$a = @('start', '--data', $home2, '--port', "$Port"); if ($NoBrowser) { $a += '--no-browser' }; foreach ($p in (($LocalApi -join ' ') -split '[ ,]+' | Where-Object { $_ })) { $a += '--local-api', $p }
$env:ASPNETCORE_ENVIRONMENT = 'Development'; & $exe @a; exit $LASTEXITCODE
