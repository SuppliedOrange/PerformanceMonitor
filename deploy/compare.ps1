# Compare the old and new /performance documents.
#
#   powershell -ExecutionPolicy Bypass -File deploy\compare.ps1
#   powershell -ExecutionPolicy Bypass -File deploy\compare.ps1 -OldPort 5000 -NewPort 5001
#
# What matters for wallpapers is the shape: same keys, same types, same units.
# Values move every second, so a wide tolerance is used and differences are
# reported, not failed, except for shape problems.

param(
    [int]$OldPort = 5000,
    [int]$NewPort = 5001,
    [double]$TolerancePercent = 25
)

$old = Invoke-RestMethod "http://127.0.0.1:$OldPort/performance" -TimeoutSec 5
$new = Invoke-RestMethod "http://127.0.0.1:$NewPort/performance" -TimeoutSec 5

$problems = @()

if ($null -eq $old.psutil) { $problems += 'old payload has no psutil object' }
if ($null -eq $new.psutil) { $problems += 'new payload has no psutil object' }

if ($null -eq $new.hwinfo) {

    $problems += 'new payload has no hwinfo field'

} elseif ($new.hwinfo -isnot [array]) {

    $problems += "new hwinfo is $($new.hwinfo.GetType().Name), expected array"
}

$oldKeys = @($old.psutil.PSObject.Properties.Name)
$newKeys = @($new.psutil.PSObject.Properties.Name)

foreach ($key in $oldKeys) {

    if ($newKeys -notcontains $key) {

        $problems += "missing key: $key"
    }
}

# Extra keys are only a problem if they are not per drive strings. A foreground
# test sees the user's mapped drives; the service sees only what LocalSystem
# sees, exactly like the Python service.

$extraKeys = @($newKeys | Where-Object { $oldKeys -notcontains $_ })

foreach ($key in $extraKeys) {

    if ($key -notlike '*_disk') {

        $problems += "unexpected extra key: $key"
    }
}

$rows = foreach ($key in ($oldKeys + $extraKeys | Sort-Object -Unique)) {

    $oldValue = $old.psutil.$key
    $newValue = $new.psutil.$key

    $oldType = if ($null -eq $oldValue) { 'null' } else { $oldValue.GetType().Name }
    $newType = if ($null -eq $newValue) { 'null' } else { $newValue.GetType().Name }

    $verdict = 'ok'

    if ($null -eq $oldValue -and $null -ne $newValue) {

        # Drives visible to the user but not to LocalSystem are expected in a
        # foreground test. They are new keys, not broken ones.

        if ($key -like '*_disk') { $verdict = 'extra' } else { $verdict = 'type' }
    }

    if ($null -ne $oldValue -and $null -eq $newValue) { $verdict = 'type' }

    if ($key -eq 'cpu_percore') {

        $oldCores = @($oldValue).Count
        $newCores = @($newValue).Count

        if ($oldCores -ne $newCores) {

            $verdict = "cores $oldCores vs $newCores"
        }

    } elseif ($oldValue -is [double] -or $oldValue -is [int] -or $oldValue -is [long]) {

        $difference = [math]::Abs([double]$oldValue - [double]$newValue)
        $scale = [math]::Max([math]::Abs([double]$oldValue), 1)

        if (($difference / $scale) * 100 -gt $TolerancePercent) {

            $verdict = 'value'
        }
    }

    [pscustomobject]@{
        Key    = $key
        Old    = if ($oldValue -is [array]) { '[' + $oldCores + ' cores]' } else { [string]$oldValue }
        New    = if ($newValue -is [array]) { '[' + $newCores + ' cores]' } else { [string]$newValue }
        Type   = "$oldType -> $newType"
        Result = $verdict
    }
}

$rows | Format-Table -AutoSize

# CORS: a file:// wallpaper sends Origin: null and must be allowed.

$cors = $null

try {

    $response = Invoke-WebRequest "http://127.0.0.1:$NewPort/performance" -Headers @{ Origin = 'null' } -UseBasicParsing -TimeoutSec 5
    $cors = @($response.Headers['Access-Control-Allow-Origin']) -join ','

} catch {

    $cors = "request failed: $($_.Exception.Message)"
}

Write-Output "CORS for Origin: null -> $cors"

if ($cors -ne 'null') {

    $problems += 'CORS header for null origin is wrong'
}

Write-Output ''

if ($problems.Count -eq 0) {

    Write-Output 'PASS: shape matches the old service.'

} else {

    Write-Output 'PROBLEMS:'
    $problems | ForEach-Object { Write-Output "  - $_" }
    exit 1
}
