# Makes the Windows download: one zip with the program and its database. It needs no Docker, no .NET and no installation.
#   powershell -ExecutionPolicy Bypass -File deploy\pack.ps1 [-PostgresZip <file>] [-Out <folder>]
param([string]$PostgresZip, [string]$Out = (Join-Path $PSScriptRoot '..\artifacts\download'))
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; $root = Split-Path $PSScriptRoot
$url = 'https://get.enterprisedb.com/postgresql/postgresql-18.1-1-windows-x64-binaries.zip'; $sha = 'B2A7302ECB78088209EDD96A936EC360FC12C58EC27DC8CC4E8CE5AEFB9F8D3B'
$null = New-Item -ItemType Directory -Force $Out; $Out = (Resolve-Path $Out).Path
if (-not $PostgresZip) { $PostgresZip = Join-Path $Out 'postgresql.zip'; if (-not (Test-Path $PostgresZip)) { Write-Host 'Downloading PostgreSQL (335 MB)...'; Invoke-WebRequest $url -OutFile $PostgresZip -UseBasicParsing } }
if ((Get-FileHash $PostgresZip -Algorithm SHA256).Hash -ne $sha) { throw 'The PostgreSQL file is not the expected one.' }
[xml]$props = Get-Content "$root\Directory.Build.props"; $version = ($props.Project.PropertyGroup.Version | Where-Object { $_ }) | Select-Object -First 1
$name = "effortlessmcp-$version-win-x64"; $folder = Join-Path $Out $name; if (Test-Path $folder) { throw "The folder $folder exists already. Remove it first." }
dotnet publish "$root\src\EffortlessMCP" -c Release -r win-x64 -p:PublishSingleFile=true -p:RestoreLockedMode=true --artifacts-path "$Out\build" -o $folder -v q --nologo; if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

# Only what the server needs: no pgAdmin, no installer, no documentation, no client tools.
Add-Type -AssemblyName System.IO.Compression.FileSystem; $zip = [IO.Compression.ZipFile]::OpenRead($PostgresZip)
$programs = 'postgres.exe', 'initdb.exe', 'pg_ctl.exe', 'pg_dump.exe', 'pg_restore.exe', 'psql.exe'
try {
    foreach ($e in $zip.Entries) {
        $n = $e.FullName; if ($n.EndsWith('/') -or $n.Contains('..')) { continue }
        $keep = ($n -like 'pgsql/bin/*.dll' -and $n -notlike '*wx*' -and $n -notlike '*testplug*') -or ($n -like 'pgsql/bin/*.exe' -and $programs -contains $e.Name) -or ($n -like 'pgsql/lib/*.dll') -or ($n -like 'pgsql/share/*' -and $n -notlike 'pgsql/share/locale/*' -and $n -notlike 'pgsql/share/doc/*')
        if ($n -eq 'pgsql/doc/src/sgml/html/legalnotice.html') { $to = Join-Path $folder 'pgsql\legalnotice.html' } elseif ($keep) { $to = Join-Path $folder $n.Replace('/', '\') } else { continue }
        $null = New-Item -ItemType Directory -Force (Split-Path $to); [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $to)
    }
} finally { $zip.Dispose() }
Copy-Item "$root\LICENSE", "$root\NOTICE", "$root\README.md" $folder
[IO.File]::WriteAllText("$folder\Start EffortlessMCP.cmd", "@echo off`r`n`"%~dp0effortlessmcp.exe`" start %*`r`nif errorlevel 1 pause`r`n")
$file = "$folder.zip"; if (Test-Path $file) { Remove-Item $file }; [IO.Compression.ZipFile]::CreateFromDirectory($folder, $file, 'Optimal', $true)
$hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant(); [IO.File]::WriteAllText("$file.sha256", "$hash  $name.zip`n")
Write-Host "$file ($([math]::Round((Get-Item $file).Length / 1MB)) MB)`nSHA-256 $hash"
