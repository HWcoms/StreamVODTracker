$previousTelemetryOptOut = [Environment]::GetEnvironmentVariable("AVALONIA_TELEMETRY_OPTOUT", "Process")
$buildExitCode = 1

try {
    $env:AVALONIA_TELEMETRY_OPTOUT = "1"
    dotnet build (Join-Path $PSScriptRoot "android/VODTracker.Android/VODTracker.Android.csproj") --no-restore -p:UseSharedCompilation=false @args
    $buildExitCode = $LASTEXITCODE
}
finally {
    if ($null -eq $previousTelemetryOptOut) {
        Remove-Item Env:AVALONIA_TELEMETRY_OPTOUT -ErrorAction SilentlyContinue
    }
    else {
        $env:AVALONIA_TELEMETRY_OPTOUT = $previousTelemetryOptOut
    }
}

if ($buildExitCode -ne 0) {
    throw "Android build failed with exit code $buildExitCode."
}
