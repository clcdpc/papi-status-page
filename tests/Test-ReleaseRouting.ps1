# Exercise the pinned consumer contract and tag routing without creating a tag or calling GitHub.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $ToolkitRoot)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$configurationPath = Join-Path $root '.clc/release.json'
$revision = (Get-Content -LiteralPath $configurationPath -Raw | ConvertFrom-Json).orchestration.sharedRevision
$actual = git -C $ToolkitRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $actual -cne $revision) {
    throw "Check out clc-deployment at $revision before testing."
}

. (Join-Path $ToolkitRoot 'tools/release/Workflow.Common.ps1')
$config = Read-ClcConsumerConfiguration $configurationPath
foreach ($project in $config.project, $config.testProject) {
    $path = Join-Path $root $project
    $lock = Join-Path (Split-Path -Parent $path) 'packages.lock.json'
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or !(Test-Path -LiteralPath $lock -PathType Leaf)) {
        throw "Missing project or dependency lock for $project."
    }
}

$cases = [ordered]@{
    'v0.1.0-beta.1' = $null
    'v0.1.0-rc.1'   = $null
    'v0.1.0-dev.1'  = 'papi-status-page-dev'
    'v0.1.0'        = 'papi-status-page-production'
}
foreach ($tag in $cases.Keys) {
    $identity = Get-ClcApplicationTag $tag
    $route = Get-ClcDeploymentRoute $config @{ identity = $identity }
    $target = $cases[$tag]
    if ($route.targetId -cne $target) { throw "Unexpected target for $tag." }
    if ($target) {
        if ($route.environment -cne $target -or $route.runtimeEnvironment -cne 'Production' -or
            $route.runnerLabels -cnotcontains $target) { throw "Unexpected environment or runner for $tag." }
    } elseif ($identity.channel -cne 'ArtifactOnly') {
        throw "$tag must only publish a release."
    }
    Write-Output "$tag -> $($identity.channel) $target"
}
