# Makes the bundle for bench.sh: mycelis-bench-linux-x64.tar.gz with
#   server/  mycelis-cache-server, Native AOT for linux-x64, from a CI build (AOT can not be built for Linux on Windows,
#            and CI builds on Ubuntu 22.04, so it runs on 22.04 and later)
#   bench/   the load client, published self-contained for linux-x64 (no .NET needed on the server)
#   bench.sh
#
#   ./make-bundle.ps1                          # server from the latest successful CI run of main (gh CLI, logged in)
#   ./make-bundle.ps1 -Run 123456789           # from that CI run
#   ./make-bundle.ps1 -ServerArchive C:\Downloads\mycelis-cache-server-ci-42-linux-x64.tar.gz
#   ./make-bundle.ps1 -JitServer               # server published self-contained with the JIT: to try the script, not to measure
#
# Then: scp mycelis-bench-linux-x64.tar.gz server:  and on the server:
#   mkdir bench && tar -xzf mycelis-bench-linux-x64.tar.gz -C bench && cd bench && bash bench.sh
param(
    [string]$ServerArchive,
    [string]$Run,
    [switch]$JitServer,
    [string]$Output = (Join-Path (Get-Location) 'mycelis-bench-linux-x64.tar.gz')
)

$ErrorActionPreference = 'Stop'
$back = Resolve-Path (Join-Path $PSScriptRoot '..\..\..')
$staging = Join-Path ([IO.Path]::GetTempPath()) "mycelis-bench-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force "$staging\server", "$staging\bench" | Out-Null

try {
    if ($JitServer) {
        dotnet publish "$back\src\Mycelis.Cache.Server\Mycelis.Cache.Server.csproj" -c Release -r linux-x64 --self-contained `
            -p:PublishAot=false -p:SkipFrontendBuild=true -o "$staging\server"
        if ($LASTEXITCODE) { throw 'publish of the server failed' }
    }
    else {
        if (-not $ServerArchive) {
            if (-not $Run) {
                $Run = gh run list --workflow build.yml --branch main --status success --limit 1 --json databaseId --jq '.[0].databaseId'
                if (-not $Run) { throw 'No successful CI run of main found (gh run list).' }
            }

            $download = Join-Path $staging 'artifact'
            gh run download $Run --name mycelis-linux-x64 --dir $download
            if ($LASTEXITCODE) { throw "gh run download $Run failed" }
            $ServerArchive = Get-ChildItem $download -Filter 'mycelis-cache-server-*-linux-x64.tar.gz' | Select-Object -First 1 -ExpandProperty FullName
            if (-not $ServerArchive) { throw "Run $Run has no mycelis-cache-server archive (built before it was added to CI?)." }
        }

        tar -xzf $ServerArchive -C "$staging\server"
        if ($LASTEXITCODE) { throw "could not unpack $ServerArchive" }
    }

    dotnet publish "$back\benchmarks\Mycelis.Cache.Benchmark\Mycelis.Cache.Benchmark.csproj" -c Release -r linux-x64 --self-contained -o "$staging\bench"
    if ($LASTEXITCODE) { throw 'publish of the load client failed' }

    # LF line endings, whatever git did on checkout.
    $script = (Get-Content -Raw "$PSScriptRoot\bench.sh") -replace "`r`n", "`n"
    [IO.File]::WriteAllText("$staging\bench.sh", $script, [Text.UTF8Encoding]::new($false))
    Get-ChildItem $staging -Recurse -Include *.pdb, *.dbg | Remove-Item

    tar -czf $Output -C $staging server bench bench.sh
    if ($LASTEXITCODE) { throw 'tar failed' }
    Write-Host "Bundle: $Output"
    Write-Host 'On the server: mkdir bench && tar -xzf mycelis-bench-linux-x64.tar.gz -C bench && cd bench && bash bench.sh --help'
}
finally {
    Remove-Item -Recurse -Force $staging -ErrorAction SilentlyContinue
}
