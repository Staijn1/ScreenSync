# Store the ingestion key outside the repository, encrypted for this Windows user.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$ingestionSecret = Read-Host 'Seq ingestion API key (input hidden)' -AsSecureString
if ($ingestionSecret.Length -eq 0) { throw 'The ingestion API key cannot be empty.' }
$secretPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($ingestionSecret)
$secretBytes = $null
try {
    $secretBytes = [Text.Encoding]::UTF8.GetBytes([Runtime.InteropServices.Marshal]::PtrToStringBSTR($secretPointer))
    $protectedBytes = [Security.Cryptography.ProtectedData]::Protect($secretBytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $settingsFolder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenSync'
    [IO.Directory]::CreateDirectory($settingsFolder) | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $settingsFolder 'seq-api-key.bin'), $protectedBytes)
    Write-Output 'Seq ingestion key saved for the current Windows user. Restart ScreenSync to enable delivery.'
}
finally {
    if ($secretBytes) { [Array]::Clear($secretBytes, 0, $secretBytes.Length) }
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($secretPointer)
    $ingestionSecret.Dispose()
}
