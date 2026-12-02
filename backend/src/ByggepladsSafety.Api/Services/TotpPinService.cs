using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace ByggepladsSafety.Api.Services;

public sealed class TotpPinService
{
    private readonly string secret;

    public TotpPinService(IConfiguration configuration)
    {
        secret = configuration["Security:TotpSeed"]
            ?? throw new InvalidOperationException("Security:TotpSeed is not configured.");
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("Security:TotpSeed must not be empty.");
        }
    }

    public bool IsValid(string pin, DateTimeOffset now)
    {
        if (pin.Length != 4 || pin.Any(character => character is < '0' or > '9'))
        {
            return false;
        }

        var currentWindow = now.ToUnixTimeSeconds() / 60;
        var suppliedPin = Encoding.ASCII.GetBytes(pin);
        var currentPinMatches = CryptographicOperations.FixedTimeEquals(
            suppliedPin,
            Encoding.ASCII.GetBytes(GeneratePin(currentWindow)));
        var previousPinMatches = CryptographicOperations.FixedTimeEquals(
            suppliedPin,
            Encoding.ASCII.GetBytes(GeneratePin(currentWindow - 1)));

        return currentPinMatches || previousPinMatches;
    }

    private string GeneratePin(long timeWindow)
    {
        var message = Encoding.UTF8.GetBytes(timeWindow.ToString(CultureInfo.InvariantCulture));
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
        var value = new BigInteger(digest, isUnsigned: true, isBigEndian: true);
        var pin = (int)(value % 9000) + 1000;
        return pin.ToString("D4", CultureInfo.InvariantCulture);
    }
}
