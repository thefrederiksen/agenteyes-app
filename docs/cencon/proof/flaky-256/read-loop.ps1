# The reader half of positive-control.ps1 (issue #256): read -Target with File.ReadAllText - the
# call RepoSource.Read makes - in a tight loop until -StopFile exists, then write the read and
# sharing-violation counts to -ResultFile.
param(
    [Parameter(Mandatory = $true)] [string] $Target,
    [Parameter(Mandatory = $true)] [string] $StopFile,
    [Parameter(Mandatory = $true)] [string] $ResultFile
)

$reads = 0
$violations = 0
$first = ''
while (-not [IO.File]::Exists($StopFile)) {
    try {
        [void][IO.File]::ReadAllText($Target)
        $reads++
    }
    catch [System.IO.IOException] {
        $violations++
        if (-not $first) { $first = $_.Exception.Message }
    }
}
[IO.File]::WriteAllText($ResultFile, "reads=$reads violations=$violations first=$first")
