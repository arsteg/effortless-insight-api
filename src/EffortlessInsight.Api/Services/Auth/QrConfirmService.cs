using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Distributed;
using QRCoder;

namespace EffortlessInsight.Api.Services.Auth;

/// <summary>
/// QR code-based phone verification as an alternative to SMS OTP.
/// Flow:
/// 1. Desktop calls CreateSessionAsync → gets QR image + session_id
/// 2. User scans QR with phone camera → opens /confirm-phone?token=...
/// 3. Phone calls GetConfirmInfoAsync → shows masked mobile + confirm button
/// 4. Phone calls ConfirmAsync → marks session as confirmed
/// 5. Desktop polls GetSessionStatusAsync until confirmed
/// 6. Desktop calls IssueVerificationTokenAsync → gets verification token
/// 7. Desktop uses token with register call
/// </summary>
public interface IQrConfirmService
{
    Task<QrSessionResponse> CreateSessionAsync(string mobile, string ipAddress);
    Task<QrSessionStatus> GetSessionStatusAsync(string sessionId);
    Task<QrConfirmInfo?> GetConfirmInfoAsync(string token);
    Task<QrConfirmResult> ConfirmAsync(string token, string ipAddress);
    Task<string?> IssueVerificationTokenAsync(string sessionId);
    Task<bool> ValidateVerificationTokenAsync(string mobile, string token);
    Task<bool> ConsumeVerificationTokenAsync(string mobile, string token);
    bool IsEnabled();
}

public record QrSessionResponse(
    string SessionId,
    string QrUrl,
    string QrImage,  // Base64 data URL of QR code PNG
    int ExpiresIn
);

public record QrSessionStatus(
    string Status,  // "Pending", "Confirmed", "Expired"
    int ExpiresIn,
    DateTime? ConfirmedAt = null
);

public record QrConfirmInfo(
    string MaskedMobile,
    int ExpiresIn
);

public record QrConfirmResult(
    bool Success,
    string Message
);

public class QrConfirmService : IQrConfirmService
{
    private readonly IDistributedCache _cache;
    private readonly IConfiguration _configuration;
    private readonly ILogger<QrConfirmService> _logger;

    private const string SessionKeyPrefix = "qr_confirm:session:";
    private const string TokenKeyPrefix = "qr_confirm:token:";
    private const string VerifiedTokenKeyPrefix = "qr_verified:signup:";
    private const int DefaultExpirySeconds = 120;  // 2 minutes
    private const int VerificationTokenMinutes = 30;
    private const int MaxRequestsPerHour = 100;

    public QrConfirmService(
        IDistributedCache cache,
        IConfiguration configuration,
        ILogger<QrConfirmService> logger)
    {
        _cache = cache;
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsEnabled()
    {
        return _configuration.GetValue("QrPhoneConfirmation:Enabled", false);
    }

    public async Task<QrSessionResponse> CreateSessionAsync(string mobile, string ipAddress)
    {
        if (!IsEnabled())
        {
            throw new InvalidOperationException("QR_CONFIRMATION_DISABLED");
        }

        var normalizedMobile = NormalizeMobile(mobile);

        // Rate limiting
        if (!await CheckRateLimitAsync(ipAddress))
        {
            throw new InvalidOperationException("RATE_LIMIT_EXCEEDED:3600");
        }

        var expirySeconds = _configuration.GetValue("QrPhoneConfirmation:ExpirySeconds", DefaultExpirySeconds);
        var publicUrl = _configuration.GetValue<string>("PublicUrl") ?? "https://app.effortlessinsight.in";

        // Generate secure tokens
        var confirmToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        // Clean up existing sessions for this mobile
        var existingSessionKey = $"{SessionKeyPrefix}mobile:{normalizedMobile}";
        var existingSessionId = await _cache.GetStringAsync(existingSessionKey);
        if (!string.IsNullOrEmpty(existingSessionId))
        {
            await _cache.RemoveAsync($"{SessionKeyPrefix}{existingSessionId}");
            await _cache.RemoveAsync($"{TokenKeyPrefix}{existingSessionId}");
        }

        // Store session data
        var sessionData = new QrSessionData
        {
            SessionId = sessionId,
            Mobile = normalizedMobile,
            Status = "Pending",
            IpAddress = ipAddress,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddSeconds(expirySeconds),
            ConfirmToken = HashToken(confirmToken)
        };

        var options = new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(expirySeconds)
        };

        await _cache.SetStringAsync(
            $"{SessionKeyPrefix}{sessionId}",
            System.Text.Json.JsonSerializer.Serialize(sessionData),
            options);

        // Map session ID to mobile for cleanup
        await _cache.SetStringAsync(existingSessionKey, sessionId, options);

        // Store token-to-session mapping
        await _cache.SetStringAsync(
            $"{TokenKeyPrefix}{HashToken(confirmToken)}",
            sessionId,
            options);

        // Generate QR code
        var qrUrl = $"{publicUrl}/confirm-phone?token={confirmToken}";
        var qrImage = GenerateQrImage(qrUrl);

        _logger.LogInformation("QR confirmation session created for {Mobile}", MaskMobile(normalizedMobile));

        return new QrSessionResponse(sessionId, qrUrl, qrImage, expirySeconds);
    }

    public async Task<QrSessionStatus> GetSessionStatusAsync(string sessionId)
    {
        var sessionJson = await _cache.GetStringAsync($"{SessionKeyPrefix}{sessionId}");
        if (string.IsNullOrEmpty(sessionJson))
        {
            return new QrSessionStatus("Expired", 0);
        }

        var session = System.Text.Json.JsonSerializer.Deserialize<QrSessionData>(sessionJson);
        if (session == null || session.ExpiresAt < DateTime.UtcNow)
        {
            return new QrSessionStatus("Expired", 0);
        }

        var expiresIn = (int)(session.ExpiresAt - DateTime.UtcNow).TotalSeconds;
        return new QrSessionStatus(session.Status, expiresIn, session.ConfirmedAt);
    }

    public async Task<QrConfirmInfo?> GetConfirmInfoAsync(string token)
    {
        var tokenHash = HashToken(token);
        var sessionId = await _cache.GetStringAsync($"{TokenKeyPrefix}{tokenHash}");
        if (string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var sessionJson = await _cache.GetStringAsync($"{SessionKeyPrefix}{sessionId}");
        if (string.IsNullOrEmpty(sessionJson))
        {
            return null;
        }

        var session = System.Text.Json.JsonSerializer.Deserialize<QrSessionData>(sessionJson);
        if (session == null || session.ExpiresAt < DateTime.UtcNow)
        {
            return null;
        }

        var expiresIn = (int)(session.ExpiresAt - DateTime.UtcNow).TotalSeconds;
        return new QrConfirmInfo(MaskMobile(session.Mobile), expiresIn);
    }

    public async Task<QrConfirmResult> ConfirmAsync(string token, string ipAddress)
    {
        var tokenHash = HashToken(token);
        var sessionId = await _cache.GetStringAsync($"{TokenKeyPrefix}{tokenHash}");
        if (string.IsNullOrEmpty(sessionId))
        {
            throw new InvalidOperationException("INVALID_TOKEN");
        }

        var sessionJson = await _cache.GetStringAsync($"{SessionKeyPrefix}{sessionId}");
        if (string.IsNullOrEmpty(sessionJson))
        {
            throw new InvalidOperationException("INVALID_TOKEN");
        }

        var session = System.Text.Json.JsonSerializer.Deserialize<QrSessionData>(sessionJson);
        if (session == null)
        {
            throw new InvalidOperationException("INVALID_TOKEN");
        }

        if (session.ExpiresAt < DateTime.UtcNow)
        {
            throw new InvalidOperationException("TOKEN_EXPIRED");
        }

        if (session.Status == "Confirmed")
        {
            throw new InvalidOperationException("TOKEN_USED");
        }

        // Update session status
        session.Status = "Confirmed";
        session.ConfirmedAt = DateTime.UtcNow;
        session.ConfirmedIp = ipAddress;

        var remainingTime = session.ExpiresAt - DateTime.UtcNow;
        await _cache.SetStringAsync(
            $"{SessionKeyPrefix}{sessionId}",
            System.Text.Json.JsonSerializer.Serialize(session),
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = remainingTime
            });

        _logger.LogInformation("QR confirmation completed for {Mobile}", MaskMobile(session.Mobile));

        return new QrConfirmResult(true, "Phone number confirmed.");
    }

    public async Task<string?> IssueVerificationTokenAsync(string sessionId)
    {
        var sessionJson = await _cache.GetStringAsync($"{SessionKeyPrefix}{sessionId}");
        if (string.IsNullOrEmpty(sessionJson))
        {
            return null;
        }

        var session = System.Text.Json.JsonSerializer.Deserialize<QrSessionData>(sessionJson);
        if (session == null || session.Status != "Confirmed")
        {
            return null;
        }

        // Issue verification token (same format as OTP verification tokens)
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await _cache.SetStringAsync(
            $"{VerifiedTokenKeyPrefix}{session.Mobile}",
            token,
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(VerificationTokenMinutes)
            });

        // Remove the QR session (single use)
        await _cache.RemoveAsync($"{SessionKeyPrefix}{sessionId}");

        _logger.LogInformation("Issued QR verification token for {Mobile}", MaskMobile(session.Mobile));

        return token;
    }

    public async Task<bool> ValidateVerificationTokenAsync(string mobile, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var normalizedMobile = NormalizeMobile(mobile);
        var stored = await _cache.GetStringAsync($"{VerifiedTokenKeyPrefix}{normalizedMobile}");

        return !string.IsNullOrEmpty(stored) &&
               CryptographicOperations.FixedTimeEquals(
                   System.Text.Encoding.UTF8.GetBytes(stored),
                   System.Text.Encoding.UTF8.GetBytes(token));
    }

    public async Task<bool> ConsumeVerificationTokenAsync(string mobile, string token)
    {
        if (!await ValidateVerificationTokenAsync(mobile, token))
        {
            return false;
        }

        await _cache.RemoveAsync($"{VerifiedTokenKeyPrefix}{NormalizeMobile(mobile)}");
        return true;
    }

    private static string GenerateQrImage(string url)
    {
        using var qrGenerator = new QRCodeGenerator();
        var qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var qrCode = new PngByteQRCode(qrCodeData);
        var qrCodeBytes = qrCode.GetGraphic(8);
        var base64 = Convert.ToBase64String(qrCodeBytes);
        return $"data:image/png;base64,{base64}";
    }

    private static string HashToken(string token)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(token);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static string NormalizeMobile(string mobile)
    {
        var digits = new string(mobile.Where(char.IsDigit).ToArray());
        return digits.Length >= 10 ? digits[^10..] : digits;
    }

    private static string MaskMobile(string mobile)
    {
        if (mobile.Length < 4)
            return "****";
        return $"******{mobile[^4..]}";
    }

    private async Task<bool> CheckRateLimitAsync(string ipAddress)
    {
        var key = $"qr_rate:{ipAddress}";
        var countStr = await _cache.GetStringAsync(key);
        var count = string.IsNullOrEmpty(countStr) ? 0 : int.Parse(countStr);

        if (count >= MaxRequestsPerHour)
        {
            return false;
        }

        await _cache.SetStringAsync(
            key,
            (count + 1).ToString(),
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
            });

        return true;
    }
}

internal class QrSessionData
{
    public string SessionId { get; set; } = string.Empty;
    public string Mobile { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public string IpAddress { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string ConfirmToken { get; set; } = string.Empty;
    public DateTime? ConfirmedAt { get; set; }
    public string? ConfirmedIp { get; set; }
}
