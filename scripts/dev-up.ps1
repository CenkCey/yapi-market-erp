# Starts the API (https://localhost:5001) and the web app (http://localhost:4200) unless their ports are already in use.
# A running API locks its exe: stop it before building the API.
function Test-Port($port) { [bool](Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) }
$root = Join-Path $PSScriptRoot '..'
if (-not (Test-Port 5001)) {
    Start-Process powershell -WorkingDirectory (Join-Path $root 'apps\api\src\YapiMarket.Api') `
        -ArgumentList '-NoExit', '-Command', '$env:ASPNETCORE_ENVIRONMENT=''Development''; dotnet run --launch-profile https'
}
if (-not (Test-Port 4200)) {
    Start-Process powershell -WorkingDirectory (Join-Path $root 'apps\web') `
        -ArgumentList '-NoExit', '-Command', '$env:NODE_USE_SYSTEM_CA=''1''; npm start'
}
# Vendor support admin (ADR-057): platform host https://localhost:5101 (needs user-secrets) and admin app http://localhost:4300.
if (-not (Test-Port 5101)) {
    Start-Process powershell -WorkingDirectory (Join-Path $root 'apps\api\src\YapiMarket.Platform.Api') `
        -ArgumentList '-NoExit', '-Command', '$env:ASPNETCORE_ENVIRONMENT=''Development''; dotnet run --no-launch-profile'
}
if (-not (Test-Port 4300)) {
    Start-Process powershell -WorkingDirectory (Join-Path $root 'apps\admin') `
        -ArgumentList '-NoExit', '-Command', '$env:NODE_USE_SYSTEM_CA=''1''; npm start'
}
