<#
.SYNOPSIS
    Runs a three-node Mycelis mesh on localhost and shows its live status.

.DESCRIPTION
    Builds the backend (and the dashboard, unless -SkipFrontend), then starts three nodes:

        node   mesh (TCP)        dashboard / API
        0      127.0.0.1:6100    http://localhost:5100
        1      127.0.0.1:6101    http://localhost:5101
        2      127.0.0.1:6102    http://localhost:5102

    Each node saves its metadata and data under .mesh-data/ (kept between runs; -Fresh deletes it first).
    With -Config the nodes run the configuration store (mycelis-config-server, data in .mesh-data-config/);
    use the mycelis-config client against them.
    Each node's output goes to .mesh-logs/node<N>.log. The console shows every node's view of the mesh,
    refreshed every 2 seconds. Press Ctrl+C to stop all nodes.

.EXAMPLE
    ./scripts/run-mesh.ps1
.EXAMPLE
    ./scripts/run-mesh.ps1 -NoBuild -Open
#>
[CmdletBinding()]
param(
    # Use the existing Debug build instead of building first.
    [switch]$NoBuild,
    # Build the backend only (no npm). The dashboard is served only if it was built before.
    [switch]$SkipFrontend,
    # Open node 0's dashboard in the default browser.
    [switch]$Open,
    # Delete the saved metadata and data first: the mesh starts empty.
    [switch]$Fresh,
    # Run the configuration store (mycelis-config-server) instead of the plain mesh; its data goes to .mesh-data-config/.
    [switch]$Config
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ($Config) {
    $project = Join-Path $repoRoot 'back/src/Mycelis.Config.Server/Mycelis.Config.Server.csproj'
    $exe     = Join-Path $repoRoot 'back/src/Mycelis.Config.Server/bin/Debug/net10.0/mycelis-config-server.exe'
} else {
    $project = Join-Path $repoRoot 'back/src/Mycelis/Mycelis.csproj'
    $exe     = Join-Path $repoRoot 'back/src/Mycelis/bin/Debug/net10.0/Mycelis.exe'
}
$logDir   = Join-Path $repoRoot '.mesh-logs'
$dataDir  = Join-Path $repoRoot $(if ($Config) { '.mesh-data-config' } else { '.mesh-data' })

$nodes = 0..2 | ForEach-Object {
    [pscustomobject]@{
        Index    = $_
        MeshPort = 6100 + $_
        Url      = "http://localhost:$(5100 + $_)"
        Log      = Join-Path $logDir "node$_.log"
        Process  = $null
    }
}

# Every node gets the full node list explicitly, so the mesh does not depend on appsettings.json.
$inventoryArgs = foreach ($n in $nodes) {
    "--Mesh:Nodes:$($n.Index):Host=localhost"
    "--Mesh:Nodes:$($n.Index):Port=$($n.MeshPort)"
}

if (-not $NoBuild) {
    $buildArgs = @('build', $project, '-c', 'Debug', '-v', 'quiet', '-nologo')
    if ($SkipFrontend) { $buildArgs += '-p:SkipFrontendBuild=true' }
    Write-Host 'Building...' -ForegroundColor Cyan
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed (exit code $LASTEXITCODE)." }
}

if (-not (Test-Path $exe)) { throw "Executable not found: $exe. Run without -NoBuild." }

$busy = foreach ($n in $nodes) {
    foreach ($port in @($n.MeshPort, (5100 + $n.Index))) {
        if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { $port }
    }
}
if ($busy) { throw "Port(s) already in use: $($busy -join ', '). Is a mesh already running?" }

New-Item -ItemType Directory -Force -Path $logDir | Out-Null
if ($Fresh -and (Test-Path $dataDir)) { Remove-Item -Recurse -Force $dataDir }

function Show-Status {
    Clear-Host
    Write-Host 'Mycelis local mesh - Ctrl+C to stop' -ForegroundColor Cyan
    Write-Host "Logs: $logDir`n"

    foreach ($n in $nodes) {
        if ($n.Process.HasExited) {
            Write-Host ("node {0}  {1}  EXITED (code {2})" -f $n.Index, $n.Url, $n.Process.ExitCode) -ForegroundColor Red
            continue
        }

        try {
            $s = Invoke-RestMethod "$($n.Url)/api/mesh" -TimeoutSec 1
        } catch {
            Write-Host ("node {0}  {1}  starting..." -f $n.Index, $n.Url) -ForegroundColor Yellow
            continue
        }

        $color = 'Green'
        if ($s.activePeers -lt $s.nodeCount - 1) { $color = 'Yellow' }
        $disabled = @($s.nodes | Where-Object { -not $_.isSelf -and $_.state -ne 'active' } | ForEach-Object { $_.address })
        $controller = $s.controller
        if (-not $controller) { $controller = 'none' }
        $line = "node {0}  {1}  {2}  rank {3}  {4,-10}  controller {5}  metadata v{6}  active {7}/{8}  connected {9}/{8}" -f `
            $n.Index, $n.Url, $s.self, $s.rank, $s.role, $controller, $s.metadataVersion, $s.activePeers, ($s.nodeCount - 1), $s.connectedPeers
        if ($disabled.Count -gt 0) { $line += "  disabled: $($disabled -join ', ')" }
        Write-Host $line -ForegroundColor $color
    }
}

try {
    foreach ($n in $nodes) {
        $nodeArgs = @("--Urls=$($n.Url)", '--Mesh:Host=localhost', "--Mesh:Port=$($n.MeshPort)", "--Mesh:DataDirectory=`"$dataDir`"") + $inventoryArgs
        $n.Process = Start-Process -FilePath $exe -ArgumentList $nodeArgs -WorkingDirectory (Split-Path $exe) `
            -RedirectStandardOutput $n.Log -RedirectStandardError "$($n.Log).err" -WindowStyle Hidden -PassThru
    }

    if ($Open) { Start-Process $nodes[0].Url }

    while ($true) {
        Show-Status
        if (@($nodes | Where-Object { $_.Process.HasExited }).Count -eq $nodes.Count) {
            Write-Host "`nAll nodes exited. See the logs." -ForegroundColor Red
            break
        }
        Start-Sleep -Seconds 2
    }
}
finally {
    foreach ($n in $nodes) {
        if ($n.Process -and -not $n.Process.HasExited) {
            Stop-Process -Id $n.Process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    Write-Host "`nMesh stopped." -ForegroundColor Cyan
}
