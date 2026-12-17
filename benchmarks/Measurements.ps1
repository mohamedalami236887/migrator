# The child is the Release CLI itself. No shell, build or dotnet run parent.
function Invoke-MigratorCli([string]$Command, [string]$Database = '') {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $dotnet
    $info.Arguments = "--fx-version $runtime ""$dll"" $Command"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['MIGRATOR_POSTGRES'] = "Host=$PgHost;Port=$PgPort;Username=$PgUser;Database=$source"
    $info.EnvironmentVariables['MIGRATOR_SQLSERVER'] = "$sqlBase;Database=$Database"
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    try {
        $peak = 0L
        $timer = [Diagnostics.Stopwatch]::StartNew()
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        do {
            try {
                $process.Refresh()
                $peak = [Math]::Max($peak, $process.PeakWorkingSet64)
            } catch {
                if (!$process.HasExited) { throw }
            }
        } while (!$process.WaitForExit(10))
        $timer.Stop()
        $text = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw "Migrator $Command exited $($process.ExitCode). $errors $text"
        }
        if ($peak -le 0) { throw "No working set sample for $Command" }
        [pscustomobject]@{ Text = $text; Seconds = $timer.Elapsed.TotalSeconds; Peak = $peak / 1MB }
    } finally {
        $process.Dispose()
    }
}

function ConvertTo-Metric([double]$Value) {
    $Value.ToString('0.000000', [Globalization.CultureInfo]::InvariantCulture)
}

function Get-BenchmarkRow($Transfer, $Check, [int]$Rows, [int]$Batch, [int]$Trial) {
    $batches = [int][Math]::Ceiling($Rows / $Batch)
    if ($Transfer.Text -notmatch 'Migration ([0-9A-F]{64})\r?\n') { throw 'Missing migration ID' }
    $id = $Matches[1]
    if (!$Transfer.Text.Contains('Starting checkpoint: key none, 0 rows, 0 batches, active') -or
        !$Transfer.Text.Contains("New confirmed commits: $Rows rows, $batches batches ") -or
        !$Transfer.Text.Contains("Last confirmed cumulative checkpoint: key $Rows, $Rows rows, $batches batches, completed")) {
        throw 'Unexpected starting or final checkpoint, row count or batch count'
    }
    if (!$Check.Text.Contains("Migration $id") -or !$Check.Text.Contains('Verification: Passed |') -or
        !$Check.Text.Contains("Rows: $Rows source, $Rows destination. Matched keys: $Rows")) {
        throw 'Verification identity, status or counts did not match'
    }
    [pscustomobject][ordered]@{
        RunUtc = [DateTime]::UtcNow.ToString('o')
        DatasetRows = $Rows
        BatchSize = $Batch
        Repetition = $Trial
        CommittedRows = $Rows
        CommittedBatches = $batches
        TransferSeconds = ConvertTo-Metric $Transfer.Seconds
        RowsPerSecond = ConvertTo-Metric ($Rows / $Transfer.Seconds)
        VerifySeconds = ConvertTo-Metric $Check.Seconds
        Verification = 'Passed'
        TransferPeakMiB = ConvertTo-Metric $Transfer.Peak
        VerifyPeakMiB = ConvertTo-Metric $Check.Peak
        Runtime = ".NET $runtime"
        OS = [Environment]::OSVersion.VersionString
        PostgreSQL = $pgVersion
        SqlServer = $sqlVersion
        MigrationId = $id
    }
}

function Get-Median($Values) {
    $sorted = @($Values | ForEach-Object {
        [double]::Parse($_, [Globalization.CultureInfo]::InvariantCulture)
    } | Sort-Object)
    $mid = $sorted.Count -shr 1
    if ($sorted.Count % 2) { return $sorted[$mid] }
    ($sorted[$mid-1] + $sorted[$mid]) / 2
}

function Export-Medians($Records, $Path) {
    $Records | Group-Object DatasetRows,BatchSize | ForEach-Object {
        $group = $_.Group
        $summary = [ordered]@{
            DatasetRows = $group[0].DatasetRows
            BatchSize = $group[0].BatchSize
            Runs = $group.Count
        }
        foreach ($metric in 'TransferSeconds','RowsPerSecond','VerifySeconds','TransferPeakMiB','VerifyPeakMiB') {
            $summary["Median$metric"] = ConvertTo-Metric (Get-Median $group.$metric)
        }
        [pscustomobject]$summary
    } | Export-Csv -NoTypeInformation -Encoding UTF8 -LiteralPath $Path
}
