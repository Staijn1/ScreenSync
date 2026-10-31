$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
Add-Type -AssemblyName System.Net.Http
$apiKey = [Environment]::GetEnvironmentVariable('SCREENSYNC_SEQ_API_KEY')
if ([string]::IsNullOrWhiteSpace($apiKey)) { $apiKey = [Environment]::GetEnvironmentVariable('SCREENSYNC_SEQ_API_KEY', 'User') }
if ([string]::IsNullOrWhiteSpace($apiKey)) {
    $keyPath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ScreenSync/seq-api-key.bin'
    if (!(Test-Path -LiteralPath $keyPath)) { throw 'Configure the ingestion key with tools/Set-SeqApiKey.ps1 first.' }
    $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyPath), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try { $apiKey = [Text.Encoding]::UTF8.GetString($plain) } finally { [Array]::Clear($plain, 0, $plain.Length) }
}
$probeId = [Guid]::NewGuid().ToString('N')
$eventBody = [ordered]@{
    '@t' = [DateTime]::UtcNow.ToString('O')
    '@mt' = 'ScreenSync logging configuration check {ProbeId}'
    Application = 'ScreenSync'
    EventType = 'LoggingConfigurationCheck'
    ProbeId = $probeId
} | ConvertTo-Json -Compress
$http = New-Object Net.Http.HttpClient
$http.Timeout = [TimeSpan]::FromSeconds(10)
$request = New-Object Net.Http.HttpRequestMessage([Net.Http.HttpMethod]::Post, 'https://logging.steinjonker.nl/api/events/raw?clef')
$request.Headers.Add('X-Seq-ApiKey', $apiKey.Trim())
$request.Content = New-Object Net.Http.StringContent(($eventBody + "`n"), [Text.Encoding]::UTF8, 'application/vnd.serilog.clef')
try {
    $response = $http.SendAsync($request).GetAwaiter().GetResult()
    try {
        if (!$response.IsSuccessStatusCode) { throw "Seq rejected the ingestion check: HTTP $([int]$response.StatusCode)." }
        Write-Output "Seq accepted the ingestion check. Search Application = 'ScreenSync' and ProbeId = '$probeId'."
    } finally { $response.Dispose() }
}
finally { $request.Dispose(); $http.Dispose(); $apiKey = $null }
