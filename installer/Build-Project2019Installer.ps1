param(
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [Parameter(Mandatory = $true)][string] $Version,
    [Parameter(Mandatory = $true)][string] $SigningCertificateThumbprint,
    [string] $DotNet,
    [string] $MSBuild,
    [string] $TargetFrameworkRoot,
    [string] $InnoSetup,
    [string] $SignTool,
    [string] $TimestampServer,
    [switch] $LocalTest
)

& (Join-Path $PSScriptRoot 'Build-ProjectAddInInstaller.ps1') @PSBoundParameters
