param(
    [Parameter(Mandatory = $true)][string] $Probe,
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [string] $DotNet = 'dotnet',
    [ValidateRange(1, 30)][int] $TextSlot = 8
)

$ErrorActionPreference = 'Stop'
$probePath = (Resolve-Path -LiteralPath $Probe).Path
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
if (Get-Process -Name WINPROJ -ErrorAction SilentlyContinue | Where-Object SessionId -eq $sessionId) {
    throw 'Close Project before starting the Text column test.'
}
if (Test-Path -LiteralPath $OutputDirectory) {
    throw 'Pass a new directory for the synthetic project and its extraction reports.'
}
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$column = "Text$TextSlot"
$source = Join-Path $output "synthetic-text$TextSlot.mpp"
$ordinaryPath = Join-Path $output 'ordinary.json'
$extendedPath = Join-Path $output "text$TextSlot.json"
$code = "MSP-TEXT${TextSlot}-" + [guid]::NewGuid().ToString('N')

$office = New-Object -ComObject MSProject.Application
$project = $null
$assigned = $null
$blank = $null
try {
    if (-not $office.FileNew() -or $office.Projects.Count -ne 1) {
        throw 'Project did not open one blank synthetic plan.'
    }
    $project = $office.ActiveProject
    for ($row = 1; $row -le 2; $row++) {
        if (-not $office.SelectRow($row, $false) -or -not $office.InsertManualTask()) {
            throw 'Project did not create a manual placeholder.'
        }
    }
    $assigned = $project.Tasks.Item(1)
    $assigned.Name = 'Synthetic catalog type'
    $assigned.$column = $code
    $assignedUid = [string]$assigned.UniqueID
    $blank = $project.Tasks.Item(2)
    $blank.Name = 'Synthetic empty type'
    $blankUid = [string]$blank.UniqueID
    if (-not $office.FileSaveAs($source, 0) -or -not (Test-Path -LiteralPath $source)) {
        throw 'Project did not save the synthetic native MPP.'
    }
}
finally {
    try { $null = $office.Quit(0) }
    finally {
        foreach ($object in @($blank, $assigned, $project, $office)) {
            if ($null -ne $object) { $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
        }
    }
}

function Read-Extraction([string] $Report, [switch] $CaptureText) {
    $arguments = @('extract', '2019', $source, $Report)
    if ($CaptureText) {
        if ($TextSlot -eq 8) { $arguments += '--task-text8' }
        else { $arguments += @('--task-text-slot', [string]$TextSlot) }
    }
    if ([IO.Path]::GetExtension($probePath) -ieq '.dll') {
        & $DotNet $probePath @arguments
    }
    else {
        & $probePath @arguments
    }
    if ($LASTEXITCODE -notin 0, 3) { throw "Extraction failed for $Report." }
}

function Read-Sha256([string] $FilePath) {
    $stream = [IO.File]::OpenRead($FilePath)
    try {
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            return ([BitConverter]::ToString($sha256.ComputeHash($stream))).Replace('-', '').ToLowerInvariant()
        }
        finally { $sha256.Dispose() }
    }
    finally { $stream.Dispose() }
}

$sourceHash = Read-Sha256 $source
Read-Extraction $ordinaryPath
Read-Extraction $extendedPath -CaptureText
$ordinary = Get-Content -LiteralPath $ordinaryPath -Raw | ConvertFrom-Json
$extended = Get-Content -LiteralPath $extendedPath -Raw | ConvertFrom-Json
if ($null -ne $ordinary.PSObject.Properties['taskText8'] -or $null -ne $ordinary.PSObject.Properties['taskText'] -or
    $ordinary.sourceSha256 -ne $sourceHash -or
    $extended.sourceSha256 -ne $sourceHash -or $extended.reader.edition -ne 2019 -or
    (Read-Sha256 $source) -ne $sourceHash) {
    throw 'The ordinary extraction, source digest, or reader edition differs from the expected contract.'
}
$text = if ($TextSlot -eq 8) { $extended.taskText8 } else { $extended.taskText }
if ($TextSlot -ne 8 -and $text.column -cne "pjTask$column") {
    throw 'The extracted slot differs from the selected Project column.'
}
foreach ($phase in @('onOpen', 'recalculated')) {
    $capture = $text.$phase
    if ($null -eq $capture -or ($capture.PSObject.Properties | Measure-Object).Count -ne 2 -or
        $capture.PSObject.Properties[$assignedUid].Value -cne $code -or
        $capture.PSObject.Properties[$blankUid].Value -cne '') {
        throw "$column values did not survive native $phase readback."
    }
}

[pscustomobject]@{
    Source = $source
    Extraction = $extendedPath
    SourceSha256 = $sourceHash
    TextSlot = $TextSlot
    CatalogCode = $code
    AssignedUid = $assignedUid
    BlankUid = $blankUid
    Reader = $extended.reader
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output "text$TextSlot-proof.json") -Encoding UTF8
