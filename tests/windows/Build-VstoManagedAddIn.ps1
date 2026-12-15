param(
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [string] $DotNet = 'dotnet',
    [string] $MSBuild = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
    [string] $TargetFrameworkRoot,
    [string] $SigningCertificateSubject,
    [string] $SigningCertificateThumbprint,
    [string] $ApplicationVersion = '0.1.0.0',
    [string] $TimestampServer
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "Choose a new output directory for the build."
}

$certificate = $null
if ($SigningCertificateSubject -or $SigningCertificateThumbprint) {
    $certificate = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            (!$SigningCertificateSubject -or $_.Subject -eq $SigningCertificateSubject) -and
            (!$SigningCertificateThumbprint -or $_.Thumbprint -eq $SigningCertificateThumbprint) -and
            $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date)
        } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (!$certificate) {
        throw "The requested signing certificate with a private key is unavailable."
    }
}

$null = New-Item -ItemType Directory -Path $output
$artifacts = Join-Path $output 'managed'
$dependencies = Join-Path $artifacts 'bin\VstoRuntimeDependencies\release'
$project = Join-Path $output 'VstoRuntimeDependencies.csproj'
$syncProject = [Security.SecurityElement]::Escape(
    (Join-Path $repository 'client\Dinext.Project.Sync\Dinext.Project.Sync.csproj'))

# Restore runtime assets as a .NET Framework consumer of the shared projects.
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$syncProject" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding UTF8

& $DotNet build $project --configuration Release --artifacts-path $artifacts --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Remove-Item -LiteralPath (Join-Path $dependencies 'VstoRuntimeDependencies.dll')
$addIn = Join-Path $repository 'client\Dinext.Project.AddIn\Dinext.Project.AddIn.csproj'
$package = Join-Path $output 'add-in'
$intermediate = Join-Path $output 'add-in-obj'
$arguments = @(
    $addIn
    '/m:1'
    '/v:minimal'
    '/p:Configuration=Release'
    '/p:VisualStudioVersion=16.0'
    "/p:ApplicationVersion=$ApplicationVersion"
    "/p:ManagedDependencyDirectory=$dependencies"
    "/p:OutDir=$package/"
    "/p:IntermediateOutputPath=$intermediate/"
    '/p:PrepareForRunDependsOn=CopyFilesToOutputDirectory'
    '/t:Build,VisualStudioForApplicationsBuild'
)
if ($TargetFrameworkRoot) {
    $frameworkRoot = (Resolve-Path -LiteralPath $TargetFrameworkRoot).Path
    $arguments += "/p:TargetFrameworkRootPath=$frameworkRoot"
}
if ($certificate) {
    $arguments += '/p:SignManifests=true', "/p:ManifestCertificateThumbprint=$($certificate.Thumbprint)"
    if ($TimestampServer) {
        $arguments += "/p:ManifestTimestampUrl=$TimestampServer"
    }
}

& $MSBuild @arguments
exit $LASTEXITCODE
