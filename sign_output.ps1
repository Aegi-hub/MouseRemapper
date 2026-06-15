# Auto-sign MouseRemapper's build/publish output with the existing self-signed cert,
# so Smart App Control doesn't block it. Invoked by the csproj after Build and Publish.
# Non-elevated (the cert was trusted into LocalMachine once via FridaHook\sign_mouseremapper.ps1).
# Never fails the build: missing cert just skips.
$ErrorActionPreference = 'SilentlyContinue'
$cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq 'CN=MouseRemapper-SelfSigned-Aron' } |
        Select-Object -First 1
if (-not $cert) { Write-Host 'sign_output: signing cert not found - skipping (run FridaHook\sign_mouseremapper.ps1 once)'; exit 0 }

Get-ChildItem "$PSScriptRoot\bin" -Recurse -Include MouseRemapper.dll, MouseRemapper.exe -ErrorAction SilentlyContinue | ForEach-Object {
    if ((Get-AuthenticodeSignature $_.FullName).Status -ne 'Valid') {
        Set-AuthenticodeSignature -FilePath $_.FullName -Certificate $cert -HashAlgorithm SHA256 | Out-Null
        Write-Host "signed: $($_.FullName)"
    }
}
exit 0