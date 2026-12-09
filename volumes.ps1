param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('create', 'remove', 'list')]
    [string]$Action,

    [ValidateSet('ntfs', 'devdrive')]
    [string]$Kind = 'ntfs'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$folder = Join-Path $env:LOCALAPPDATA 'winfsperf\volumes'
$maximumMb = 65536
$requiredFreeGb = 8

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-Images {
    if (Test-Path $folder) { Get-ChildItem -Path $folder -Filter 'winfsperf-fresh-*.vhdx' } else { @() }
}

if ($Action -eq 'list') {
    $images = @(Get-Images)
    if ($images.Count -eq 0) { Write-Output 'no winfsperf test volumes' }
    foreach ($image in $images) {
        $letter = $null
        try { $letter = (Get-DiskImage -ImagePath $image.FullName | Get-Disk | Get-Partition | Where-Object DriveLetter).DriveLetter } catch { }
        Write-Output ("{0}  {1:N0} MB on disk  {2}" -f $image.FullName, ($image.Length / 1MB), $(if ($letter) { "mounted as ${letter}:" } else { 'not mounted' }))
    }
    exit 0
}

if (-not (Test-Elevated)) {
    Write-Error 'creating and removing test volumes needs an elevated (administrator) PowerShell'
    exit 1
}

if ($Action -eq 'remove') {
    $images = @(Get-Images)
    foreach ($image in $images) {
        try { Dismount-DiskImage -ImagePath $image.FullName | Out-Null } catch { }
        Remove-Item -LiteralPath $image.FullName -Force
        Write-Output "removed $($image.FullName)"
    }
    if ($images.Count -eq 0) { Write-Output 'no winfsperf test volumes to remove' }
    exit 0
}

if ($Kind -eq 'devdrive' -and [Environment]::OSVersion.Version.Build -lt 22621) {
    Write-Error 'Dev Drive needs Windows 11 22H2 (build 22621) or later'
    exit 1
}

New-Item -ItemType Directory -Force -Path $folder | Out-Null
$free = (Get-PSDrive -Name $folder.Substring(0, 1)).Free
if ($free -lt $requiredFreeGb * 1GB) {
    Write-Error ("needs {0} GB free on {1}:, {2:N1} GB available" -f $requiredFreeGb, $folder.Substring(0, 1), ($free / 1GB))
    exit 1
}

$label = "winfsperf-fresh-$Kind"
$image = Join-Path $folder "$label-$PID.vhdx"
$commands = Join-Path $env:TEMP ("winfsperf-" + [guid]::NewGuid() + '.txt')
"create vdisk file=""$image"" maximum=$maximumMb type=expandable" | Set-Content -Encoding ascii $commands
$out = diskpart.exe /s $commands
Remove-Item $commands
if ($LASTEXITCODE -ne 0) {
    Write-Error ("diskpart failed: " + ($out -join ' '))
    exit 1
}

try {
    Mount-DiskImage -ImagePath $image | Out-Null
    $disk = Get-DiskImage -ImagePath $image | Get-Disk
    if ($disk.PartitionStyle -eq 'RAW') { Initialize-Disk -Number $disk.Number -PartitionStyle GPT }
    $partition = New-Partition -DiskNumber $disk.Number -UseMaximumSize
    if ($Kind -eq 'devdrive') {
        $partition | Format-Volume -DevDrive -NewFileSystemLabel $label -Confirm:$false -Force | Out-Null
    }
    else {
        $partition | Format-Volume -FileSystem NTFS -NewFileSystemLabel $label -Confirm:$false -Force | Out-Null
    }
    $partition | Add-PartitionAccessPath -AssignDriveLetter | Out-Null
    $letter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $partition.PartitionNumber).DriveLetter
    if (-not $letter) { throw 'no drive letter was assigned' }
    Write-Output "${letter}:\"
}
catch {
    try { Dismount-DiskImage -ImagePath $image | Out-Null } catch { }
    Remove-Item -LiteralPath $image -Force -ErrorAction SilentlyContinue
    Write-Error "could not create the test volume: $($_.Exception.Message)"
    exit 1
}
