#!/usr/bin/env pwsh
#Requires -Version 7.3
<#
.SYNOPSIS
  Builds the operator container image (Native AOT on a chiseled base).
.EXAMPLE
  build/build-image.ps1 -Image ghcr.io/me/singleton-operator -Tag 0.1.0
.EXAMPLE
  build/build-image.ps1 -Alpine   # musl build on Alpine runtime-deps
#>
[CmdletBinding()]
param(
    [string] $Image = 'singleton-operator',
    [string] $Tag = 'dev',
    [switch] $Alpine,
    [switch] $Push
)

. "$PSScriptRoot/common.ps1"
Assert-Tool docker

$buildArgs = @()
if ($Alpine) {
    $buildArgs += @(
        '--build-arg', 'SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0-alpine3.24-aot',
        '--build-arg', 'RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0-alpine',
        '--build-arg', 'RID=linux-musl-x64')
}

Write-Step "docker build $Image`:$Tag"
docker build @buildArgs -t "$Image`:$Tag" $RepoRoot | Out-Host
docker image ls "$Image`:$Tag" --format 'image size: {{.Size}}' | Out-Host

if ($Push) {
    Write-Step "docker push $Image`:$Tag"
    docker push "$Image`:$Tag" | Out-Host
}
