<#
    Optional process-level editor churn measurement for candidate archives.
    Run in the already initialized, real server process; do not inject GC calls
    or load the fixture producer's assemblies into the server.
#>

function New-ChurnProject([string]$Root) {
    New-Item -ItemType Directory -Force -Path $Root | Out-Null
    $mainText = 'int Main() { return ChurnValue(); }'
    $helperText = 'int ChurnValue() { return ChurnNode7_15(); }'
    Set-Content -LiteralPath (Join-Path $Root 'Churn.cvlproj') -Value '<Project Sdk="Cvolo.Sdk" />' -NoNewline
    Set-Content -LiteralPath (Join-Path $Root 'Main.cvl') -Value $mainText -NoNewline
    Set-Content -LiteralPath (Join-Path $Root 'Helper.cvl') -Value $helperText -NoNewline

    for ($module = 0; $module -lt 8; $module++) {
        $functions = for ($index = 0; $index -lt 16; $index++) {
            $previous = if ($index -gt 0) { "ChurnNode$($module)_$($index - 1)()" }
                elseif ($module -gt 0) { "ChurnNode$($module - 1)_15()" }
                else { '0' }
            "public int ChurnNode$($module)_$($index)() { return $previous + 1; }"
        }
        Set-Content -LiteralPath (Join-Path $Root "Module$module.cvl") -Value $functions
    }

    return @{
        MainPath = Join-Path $Root 'Main.cvl'
        HelperPath = Join-Path $Root 'Helper.cvl'
        MainText = $mainText
        HelperText = $helperText
    }
}

function Assert-ChurnDefinition($Process, $Reader, [ref]$RequestId, [string]$MainUri, [string]$HelperUri, [int]$Line) {
    $id = $RequestId.Value
    $RequestId.Value = $id + 1
    Send-JsonRpc $Process ([ordered]@{
        jsonrpc = '2.0'
        id = $id
        method = 'textDocument/definition'
        params = [ordered]@{
            textDocument = [ordered]@{ uri = $MainUri }
            position = [ordered]@{ line = 0; character = 23 }
        }
    })
    $response = Wait-ForFrame -reader $Reader -process $Process -description "churn definition $id" -predicate { param($frame) $frame.id -eq $id }
    if ($response.error) {
        throw "Unexpected churn RPC error: $($response.error | ConvertTo-Json -Compress)"
    }
    if ($Line -lt 0) {
        if (@($response.result | Where-Object { $null -ne $_ }).Count -ne 0) {
            throw 'Definition of closed document must not return a stale result.'
        }
        return
    }

    if (@($response.result | Where-Object { $_.uri -eq $HelperUri -and $_.range.start.line -eq $Line }).Count -eq 0) {
        throw "Churn definition did not resolve to $HelperUri at line $Line : $($response | ConvertTo-Json -Depth 10 -Compress)"
    }
}

function Invoke-ChurnCycle($Process, $Reader, [ref]$RequestId, $Project) {
    $mainUri = (ConvertTo-FileUri -Path $Project.MainPath).AbsoluteUri
    $helperUri = (ConvertTo-FileUri -Path $Project.HelperPath).AbsoluteUri
    foreach ($document in @(
        @{ Uri = $mainUri; Text = $Project.MainText },
        @{ Uri = $helperUri; Text = $Project.HelperText }
    )) {
        Send-JsonRpc $Process ([ordered]@{
            jsonrpc = '2.0'
            method = 'textDocument/didOpen'
            params = [ordered]@{ textDocument = [ordered]@{ uri = $document.Uri; languageId = 'cvolo'; version = 1; text = $document.Text } }
        })
    }

    # Reopening must restore the original disk declaration, not a prior overlay.
    Assert-ChurnDefinition $Process $Reader $RequestId $mainUri $helperUri 0
    for ($revision = 1; $revision -le 3; $revision++) {
        $edited = ([string][char]10 * $revision) + $Project.HelperText
        Send-JsonRpc $Process ([ordered]@{
            jsonrpc = '2.0'
            method = 'textDocument/didChange'
            params = [ordered]@{
                textDocument = [ordered]@{ uri = $helperUri; version = ($revision + 1) }
                contentChanges = @([ordered]@{ text = $edited })
            }
        })
        Assert-ChurnDefinition $Process $Reader $RequestId $mainUri $helperUri $revision
    }

    # Allow coalesced generation analysis to run before closing. The subsequent
    # request is an input barrier proving both close notifications were applied.
    Start-Sleep -Milliseconds 500
    foreach ($uri in @($helperUri, $mainUri)) {
        Send-JsonRpc $Process ([ordered]@{
            jsonrpc = '2.0'
            method = 'textDocument/didClose'
            params = [ordered]@{ textDocument = [ordered]@{ uri = $uri } }
        })
    }

    Assert-ChurnDefinition $Process $Reader $RequestId $mainUri $helperUri -1
    if ([IO.File]::ReadAllText($Project.MainPath) -cne $Project.MainText -or
        [IO.File]::ReadAllText($Project.HelperPath) -cne $Project.HelperText) {
        throw 'Editor churn modified the source files on disk.'
    }
}

function Write-ChurnSample($Process, [string]$Rid, [string]$Phase, [int]$Cycles, [int]$DistinctProjects, [long]$ElapsedMs) {
    # Give the diagnostic debounce a chance to settle; this is not a forced GC
    # or a guarantee that every transient compiler allocation has been reclaimed.
    Start-Sleep -Milliseconds 1000
    $Process.Refresh()
    if ($Process.HasExited) { throw 'Archived language server exited during editor churn.' }
    $sample = [ordered]@{
        rid = $Rid
        phase = $Phase
        cycles = $Cycles
        distinctProjects = $DistinctProjects
        elapsedMs = $ElapsedMs
        workingSetBytes = $Process.WorkingSet64
        privateBytes = $Process.PrivateMemorySize64
    }
    Write-Host ('[editor-churn] ' + ($sample | ConvertTo-Json -Compress))
}

function Invoke-EditorChurn($Process, $Reader, [string]$Workspace, [string]$Rid) {
    $id = 100
    $root = Join-Path $Workspace 'churn'
    $reused = New-ChurnProject (Join-Path $root 'reused')
    Invoke-ChurnCycle $Process $Reader ([ref]$id) $reused
    Write-ChurnSample $Process $Rid 'warmup' 1 1 0

    $timer = [Diagnostics.Stopwatch]::StartNew()
    for ($cycle = 1; $cycle -le 12; $cycle++) {
        Invoke-ChurnCycle $Process $Reader ([ref]$id) $reused
        if ($cycle % 4 -eq 0) {
            Write-ChurnSample $Process $Rid 'reused-project' $cycle 1 $timer.ElapsedMilliseconds
        }
    }

    $timer.Restart()
    for ($cycle = 1; $cycle -le 12; $cycle++) {
        $project = New-ChurnProject (Join-Path $root "project-$cycle")
        Invoke-ChurnCycle $Process $Reader ([ref]$id) $project
        if ($cycle % 4 -eq 0) {
            Write-ChurnSample $Process $Rid 'distinct-projects' $cycle ($cycle + 1) $timer.ElapsedMilliseconds
        }
    }

    Invoke-ChurnCycle $Process $Reader ([ref]$id) $reused
    Write-ChurnSample $Process $Rid 'reopen-original' 1 13 $timer.ElapsedMilliseconds
    Write-Host '[editor-churn] 26 open/edit/close cycles passed; source content and definition freshness verified'
}
