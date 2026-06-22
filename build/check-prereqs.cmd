@echo off
setlocal enabledelayedexpansion

REM Verify prerequisites for RizoCast Phase 1a development.
REM Returns 0 if all tools present; non-zero with MISSING marker otherwise.

set FAIL=0

where dotnet >nul 2>nul
if errorlevel 1 (
    echo MISSING: dotnet
    set FAIL=1
) else (
    for /f "tokens=*" %%v in ('dotnet --version') do set DV=%%v
    echo !DV! | findstr /b "10." >nul
    if errorlevel 1 (
        echo MISSING: .NET SDK 10.x ^(got !DV!^)
        set FAIL=1
    ) else (
        echo OK: dotnet !DV!
    )
)

where node >nul 2>nul
if errorlevel 1 (
    echo MISSING: node
    set FAIL=1
) else (
    for /f "tokens=*" %%v in ('node --version') do set NV=%%v
    echo OK: node !NV!
)

where gst-inspect-1.0 >nul 2>nul
if errorlevel 1 (
    echo MISSING: GStreamer 1.29+ on PATH ^(gst-inspect-1.0 not found^)
    set FAIL=1
) else (
    echo OK: gst-inspect-1.0 present
)

REM gstreamer-sharp C# bindings arrive via NuGet (GstSharpBundle, ADR-0012).
REM No file-existence check here -- a missing/yanked NuGet package surfaces at
REM `dotnet restore` time with a precise error, not as a silent skip.

if %FAIL% neq 0 (
    echo.
    echo One or more required tools are missing. See README for installation instructions.
    exit /b 1
)

echo.
echo All required tools present.
exit /b 0
