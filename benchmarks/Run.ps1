#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidatePattern('^[a-zA-Z0-9._-]+$')][string]$PgHost = '127.0.0.1',
    [ValidateRange(1,65535)][int]$PgPort = 5432,
    [ValidatePattern('^[a-zA-Z0-9._-]+$')][string]$PgUser = 'migrator_test',
    [ValidateRange(1,30)][int]$Repetitions = 3,
    [switch]$SourceOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\Measurements.ps1"
$psql = (Get-Command psql.exe -CommandType Application).Source
$dotnet = (Get-Command dotnet.exe -CommandType Application).Source
$dll = (Resolve-Path "$PSScriptRoot\..\src\Migrator\bin\Release\net10.0\Migrator.dll").Path
$runtime = & $dotnet --list-runtimes | ForEach-Object {
    if ($_ -match '^Microsoft.NETCore.App (10\.0\.\d+) ') { [version]$Matches[1] }
} | Sort-Object -Descending | Select-Object -First 1
if (!$runtime) { throw 'Install the .NET 10 runtime' }
$sqlBase = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=True;Encrypt=False'
$batchSizes = 500,1000,5000

function Invoke-PgBenchmark([string]$Database, [string[]]$Options) {
    $output = & $psql -X -w -qAt -v ON_ERROR_STOP=1 -h $PgHost -p $PgPort -U $PgUser -d $Database @Options
    if ($LASTEXITCODE -ne 0) { throw "psql failed for $Database" }
    $output
}

function Invoke-DatabaseDdl([string]$Statement) {
    $command = $admin.CreateCommand()
    try {
        $command.CommandTimeout = 120
        $command.CommandText = $Statement
        [void]$command.ExecuteNonQuery()
    } finally { $command.Dispose() }
}

function Invoke-Trial([int]$Rows, [int]$Batch, [int]$Trial) {
    # Identifiers contain a fixed prefix and a locally generated hex GUID only.
    $target = 'migrator_bench_' + [guid]::NewGuid().ToString('N')
    Write-Host "Rows=$Rows batch=$Batch trial=$Trial destination=$target"
    Invoke-DatabaseDdl "CREATE DATABASE [$target]"
    try {
        $null = Invoke-MigratorCli 'apply public orders' $target
        $transfer = Invoke-MigratorCli "init public orders --batch-size $Batch" $target
        $check = Invoke-MigratorCli 'verify public orders --max-errors 0' $target
        Get-BenchmarkRow $transfer $check $Rows $Batch $Trial
    } finally {
        Invoke-DatabaseDdl "DROP DATABASE [$target]"
    }
}

$pgVersion = Invoke-PgBenchmark postgres @('-c','SHOW server_version')
$admin = New-Object System.Data.SqlClient.SqlConnection "$sqlBase;Database=master;Pooling=False"
try {
    if (!$SourceOnly) {
        $admin.Open()
        $sqlVersion = $admin.ServerVersion
        $run = [guid]::NewGuid().ToString('N')
        $folder = (New-Item -ItemType Directory -Path "$PSScriptRoot\runs\$run" -Force).FullName
        $csv = Join-Path $folder 'results.csv'
        Write-Host "Output $folder"
    }
    foreach ($rows in 100000,500000,1000000) {
        $source = 'migrator_bench_' + [guid]::NewGuid().ToString('N')
        Write-Host "Preparing $source ($rows rows)"
        Invoke-PgBenchmark postgres @('-c',"CREATE DATABASE $source TEMPLATE template0 ENCODING 'UTF8'")
        try {
            $actual = Invoke-PgBenchmark $source @('-c','SELECT current_database()')
            if ($actual -cne $source) { throw 'Unexpected PostgreSQL database' }
            Invoke-PgBenchmark $source @('-v',"rows=$rows",'-f',"$PSScriptRoot\orders.sql")
            $count = Invoke-PgBenchmark $source @('-c','SELECT count(*) FROM public.orders')
            if ($count -ne "$rows") { throw "Invalid fixture size $count" }
            $discovery = Invoke-MigratorCli 'discover public'
            $preview = Invoke-MigratorCli 'preview public orders'
            if (!$discovery.Text.Contains('"public"."orders"') -or !$preview.Text.Contains('[dbo].[orders]')) {
                throw 'Expected orders table missing from discovery or preview'
            }
            Write-Host "Discovery and preview passed for $count rows"
            if ($SourceOnly) { continue }

            # Round zero warms each configuration. Rotate subsequent rounds.
            for ($trial = 0; $trial -le $Repetitions; $trial++) {
                for ($i = 0; $i -lt $batchSizes.Count; $i++) {
                    $batch = $batchSizes[($i + $trial) % $batchSizes.Count]
                    $record = Invoke-Trial $rows $batch $trial
                    if ($trial -gt 0) {
                        $record | Export-Csv -LiteralPath $csv -Append -Encoding UTF8 -NoTypeInformation
                    }
                }
            }
        } finally {
            Invoke-PgBenchmark postgres @('-c',"DROP DATABASE $source")
        }
    }
    if (!$SourceOnly) {
        $records = @(Import-Csv -LiteralPath $csv)
        if ($records.Count -ne 9 * $Repetitions) { throw 'Incomplete benchmark matrix' }
        Export-Medians $records (Join-Path $folder 'medians.csv')
        Write-Host "Complete. Results and medians in $folder"
    }
} finally {
    $admin.Dispose()
}
