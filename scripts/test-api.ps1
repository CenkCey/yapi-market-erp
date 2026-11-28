# Builds the API solution and runs the four xUnit v3 test exes directly.
# `dotnet test` finds 0 tests on this machine (Microsoft Testing Platform).
$ErrorActionPreference = 'Stop'
$api = Join-Path $PSScriptRoot '..\apps\api'
dotnet build (Join-Path $api 'YapiMarket.slnx') --nologo -v q
foreach ($p in 'UnitTests', 'Infrastructure.Tests', 'Platform.Tests', 'IntegrationTests') {
    $dir = Join-Path $api "tests\YapiMarket.$p\bin\Debug\net10.0"
    & (Join-Path $dir "YapiMarket.$p.exe") | Select-Object -Last 1
}
