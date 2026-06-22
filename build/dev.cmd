@echo off
setlocal

REM RizoCast dev launcher: opens Source.Host (:5444) and Vite dev server
REM (:5173) in two separate windows. Vite proxies /api + /healthz + /readyz +
REM the runtime status WebSocket through to Source.Host, so React HMR works
REM against the live backend. Open http://localhost:5173/admin/ for dev;
REM http://127.0.0.1:5444/admin/ still serves the last `npm run build` bundle.

pushd "%~dp0.."

REM First-run dependency check. node_modules absence means the operator just
REM cloned the repo (or ran `git clean`); install once so npm run dev works.
if not exist "clients\SourceAdminClient\node_modules" (
  echo [dev] Installing SourceAdminClient dependencies...
  pushd "clients\SourceAdminClient"
  call npm install
  if errorlevel 1 (
    echo [dev] npm install failed; aborting.
    popd
    popd
    exit /b 1
  )
  popd
)

echo [dev] Launching Source.Host on http://127.0.0.1:5444 ...
start "RizoCast Source.Host (5444)" cmd /k dotnet run --project src\Source.Host -- --config .\data\source.config.json --data-dir .\data

echo [dev] Launching Vite dev server on http://localhost:5173 ...
start "RizoCast Vite (5173)" cmd /k "cd /d clients\SourceAdminClient && npm run dev"

echo.
echo   Dev URL (HMR):    http://localhost:5173/admin/
echo   Prod-bundle URL:  http://127.0.0.1:5444/admin/
echo.
echo Close either child window to stop that process. This launcher can be closed.

popd
endlocal
