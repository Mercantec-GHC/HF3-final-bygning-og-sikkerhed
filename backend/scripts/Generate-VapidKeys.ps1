$ErrorActionPreference = "Stop"

$project = Join-Path $PSScriptRoot "..\src\ByggepladsSafety.Api\ByggepladsSafety.Api.csproj"
$ecdsa = [System.Security.Cryptography.ECDsa]::Create()
if ($null -eq $ecdsa) {
	throw "Could not create an ECDSA key provider."
}

try {
	$ecdsa.GenerateKey([System.Security.Cryptography.ECCurve]::CreateFromFriendlyName("nistP256"))
	$parameters = $ecdsa.ExportParameters($true)

	$publicBytes = [System.Collections.Generic.List[byte]]::new()
	$publicBytes.Add([byte]4)
	$publicBytes.AddRange($parameters.Q.X)
	$publicBytes.AddRange($parameters.Q.Y)

	$publicKey = [Convert]::ToBase64String($publicBytes.ToArray()).TrimEnd("=").Replace("+", "-").Replace("/", "_")
	$privateKey = [Convert]::ToBase64String($parameters.D).TrimEnd("=").Replace("+", "-").Replace("/", "_")

	dotnet user-secrets set "WebPush:PublicKey" $publicKey --project $project | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw "Could not store the VAPID public key in User Secrets."
	}

	dotnet user-secrets set "WebPush:PrivateKey" $privateKey --project $project | Out-Null
	if ($LASTEXITCODE -ne 0) {
		throw "Could not store the VAPID private key in User Secrets."
	}

	Write-Output "Generated VAPID keys and stored them in .NET User Secrets (not in the repository)."
}
finally {
	$ecdsa.Dispose()
}
