param(
	[string]$BaseUrl = "http://localhost:5085",
	[string]$Secret,
	[string]$OperatorKey = "dev-operator-key-2026",
	[string]$DeviceId
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Secret)) {
	throw "Specify -Secret to test HMAC-signed telemetry."
}
if ([string]::IsNullOrWhiteSpace($DeviceId)) {
	$DeviceId = "SECURITY-TEST-$([guid]::NewGuid().ToString('N'))"
}
$testBeaconUuid = [guid]::NewGuid().ToString("D")

$script:HttpClient = [System.Net.Http.HttpClient]::new()

function Invoke-StatusRequest {
	param(
		[string]$Method,
		[string]$Uri,
		[hashtable]$Headers = @{},
		[string]$Body
	)

	$request = [System.Net.Http.HttpRequestMessage]::new(
		[System.Net.Http.HttpMethod]::new($Method),
		$Uri)
	foreach ($name in $Headers.Keys) {
		$request.Headers.TryAddWithoutValidation($name, [string]$Headers[$name]) | Out-Null
	}
	if ($null -ne $Body) {
		$request.Content = [System.Net.Http.StringContent]::new(
			$Body,
			[Text.Encoding]::UTF8,
			"application/json")
	}

	try {
		$response = $script:HttpClient.SendAsync($request).GetAwaiter().GetResult()
		try { return [int]$response.StatusCode }
		finally { $response.Dispose() }
	}
	finally { $request.Dispose() }
}

function Invoke-SignedPost {
	param(
		[string]$JsonBody,
		[long]$Timestamp = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
	)

	$canonical = [Text.Encoding]::UTF8.GetBytes("$DeviceId`:$Timestamp`:$JsonBody")
	$hmac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Secret))
	try { $signature = ([BitConverter]::ToString($hmac.ComputeHash($canonical))).Replace("-", "").ToLowerInvariant() }
	finally { $hmac.Dispose() }

	$headers = @{
		"X-Device-Id" = $DeviceId
		"X-Timestamp" = $Timestamp.ToString([Globalization.CultureInfo]::InvariantCulture)
		"X-Signature" = $signature
	}

	return Invoke-StatusRequest `
		-Uri "$BaseUrl/api/telemetry/event" `
		-Method "POST" `
		-Headers $headers `
		-Body $JsonBody
}

$failures = @()

$unsigned = Invoke-StatusRequest `
	-Uri "$BaseUrl/api/telemetry/event" `
	-Method "POST" `
	-Headers @{ "X-Device-Id" = $DeviceId } `
	-Body '{"eventType":"HEARTBEAT","zoneState":"ACTIVE"}'
if ($unsigned -ne 401) { $failures += "Unsigned telemetry should return 401, got $unsigned." }

$oldTimestampBody = '{"eventType":"HEARTBEAT","zoneState":"ACTIVE"}'
$oldTimestamp = Invoke-SignedPost -JsonBody $oldTimestampBody -Timestamp ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() - 30)
if ($oldTimestamp -ne 401) { $failures += "Old signed telemetry should return 401, got $oldTimestamp." }

$spoofBody = "{`"eventType`":`"CRANE_RADAR`",`"bleUuid`":`"$testBeaconUuid`",`"rssi`":-75,`"zoneState`":`"ACTIVE`"}"
$spoof = Invoke-SignedPost -JsonBody $spoofBody
if ($spoof -ne 200) { $failures += "Spoof telemetry should return 200, got $spoof." }

$tamperBody = '{"eventType":"SECURITY_TAMPER","zoneState":"ACTIVE"}'
$tamper = Invoke-SignedPost -JsonBody $tamperBody
if ($tamper -ne 200) { $failures += "Tamper telemetry should return 200, got $tamper." }

$operatorHeaders = if ([string]::IsNullOrWhiteSpace($OperatorKey)) { @{} } else { @{ "X-Operator-Key" = $OperatorKey } }
$securityAudit = Invoke-RestMethod -Uri "$BaseUrl/api/incidents/security" -Headers $operatorHeaders
$testIncidents = @($securityAudit | Where-Object { $_.deviceId -eq $DeviceId })
$securityEventTypes = @($testIncidents | ForEach-Object { $_.eventType })
foreach ($requiredEvent in @("SECURITY_HMAC_REJECTED", "SECURITY_SPOOF", "SECURITY_TAMPER")) {
	if ($securityEventTypes -notcontains $requiredEvent) {
		$failures += "Security audit log is missing $requiredEvent for test device $DeviceId."
	}
}
foreach ($incident in $testIncidents) {
	$ackBody = '{"ackSource":"DASHBOARD"}'
	$ackStatus = Invoke-StatusRequest `
		-Uri "$BaseUrl/api/incidents/$($incident.id)/ack" `
		-Method "POST" `
		-Headers $operatorHeaders `
		-Body $ackBody
	if ($ackStatus -ne 200) { $failures += "Could not clear test incident $($incident.id): HTTP $ackStatus." }
}

$checkIn = '{"fullName":"Rate Test","pin":"0000","bleBeaconUuid":"22222222-2222-2222-2222-222222222222","pushSubscription":null}'
$checkInStatuses = @()
for ($attempt = 1; $attempt -le 6; $attempt++) {
	$responseStatus = Invoke-StatusRequest `
		-Uri "$BaseUrl/api/shifts/checkin" `
		-Method "POST" `
		-Body $checkIn
	$checkInStatuses += [int]$responseStatus
}
if ([int]$checkInStatuses[-1] -ne 429) { $failures += "Sixth check-in should be rate limited with 429, got $($checkInStatuses[-1])." }

if ($failures.Count -gt 0) {
	throw ($failures -join "`n")
}

$script:HttpClient.Dispose()
Write-Host "Security integration checks passed."
Write-Host "Check-in status sequence: $($checkInStatuses -join ', ')"
