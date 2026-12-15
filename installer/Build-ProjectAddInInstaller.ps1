param(
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [Parameter(Mandatory = $true)][ValidatePattern('^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}$')][string] $Version,
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Fa-f0-9]{40}$')][string] $SigningCertificateThumbprint,
    [string] $DotNet = 'dotnet',
    [string] $MSBuild,
    [string] $TargetFrameworkRoot,
    [string] $InnoSetup = 'ISCC.exe',
    [string] $SignTool = 'signtool',
    [string] $TimestampServer,
    [switch] $LocalTest
)

$ErrorActionPreference = 'Stop'
$releaseVersion = [Version] $Version
if ($releaseVersion.Build -gt 65535) {
    throw 'Version exceeds the Windows file version limits.'
}
$Version = $releaseVersion.ToString(3)
if (!$LocalTest -and !$TimestampServer) {
    throw 'A release installer requires a timestamp server.'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw 'Choose a new output directory for the installer.'
}
$null = New-Item -ItemType Directory -Path $output
$buildDirectory = Join-Path $output 'build'
$buildScript = Join-Path $PSScriptRoot '..\tests\windows\Build-VstoManagedAddIn.ps1'
$parameters = @{
    OutputDirectory = $buildDirectory
    DotNet = $DotNet
    ApplicationVersion = "$Version.0"
    SigningCertificateThumbprint = $SigningCertificateThumbprint
    TimestampServer = $TimestampServer
}
if ($MSBuild) {
    $parameters.MSBuild = $MSBuild
}
if ($TargetFrameworkRoot) {
    $parameters.TargetFrameworkRoot = $TargetFrameworkRoot
}
& $buildScript @parameters
if ($LASTEXITCODE -ne 0) {
    throw "The signed add-in build failed ($LASTEXITCODE)."
}

$addIn = Join-Path $buildDirectory 'add-in'
$installer = Join-Path $output "Dinext-Project-AddIn-$Version.exe"
$compilerArguments = @(
    "/DProductVersion=$Version"
    "/DAddInDirectory=$addIn"
    "/DReleaseDirectory=$output"
    (Join-Path $PSScriptRoot 'ProjectAddIn.iss')
)
& $InnoSetup @compilerArguments
if ($LASTEXITCODE -ne 0) {
    throw "Installer packaging failed ($LASTEXITCODE)."
}

$signArguments = @('sign', '/fd', 'SHA256', '/sha1', $SigningCertificateThumbprint)
if ($TimestampServer) {
    $signArguments += @('/tr', $TimestampServer, '/td', 'SHA256')
}
& $SignTool @signArguments $installer
if ($LASTEXITCODE -ne 0) {
    throw "Installer signing failed ($LASTEXITCODE)."
}
$signature = Get-AuthenticodeSignature -LiteralPath $installer
if ($signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint -or
    $signature.Status -in @('NotSigned', 'HashMismatch') -or (!$LocalTest -and $signature.Status -ne 'Valid')) {
    throw "Windows did not verify the expected installer signature ($($signature.Status))."
}

$release = @{
    version = $Version
    sha256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
}
$release | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'release.json') -Encoding ASCII
Write-Output $release
